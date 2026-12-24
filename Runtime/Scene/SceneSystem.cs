using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    internal sealed class SandboxScene
    {
        internal Scene                                   Scene;
        internal int                                     Index;          // catalog index; -1 = not loadable by index
        internal int                                     LoadId;         // 0 = start scene, >0 = loaded by the scene owner, -1 = not yet following one
        internal bool                                    IsAdditive, IsPlaceholder, Processed;
        internal LocalPhysicsMode                        Physics;
        internal List<GameObject>                        MergedRoots;
        internal List<NetworkObject>                     Deactivated;
        internal readonly Dictionary<int, NetworkObject> Objects = new();
    }

    internal readonly struct SceneObjectKey : IEquatable<SceneObjectKey>
    {
        internal readonly int LoadId, ObjectId;
        internal SceneObjectKey(int loadId, int objectId)
        {
            LoadId   = loadId;
            ObjectId = objectId;
        }
        public bool          Equals(SceneObjectKey o) => LoadId == o.LoadId && ObjectId == o.ObjectId;
        public override bool Equals(object o)         => o is SceneObjectKey k && Equals(k);
        public override int  GetHashCode()            => LoadId * 486187739 ^ ObjectId;
    }

    /// <summary>A sandbox's scene management. The scene owner publishes its main scene and additive scenes in one
    /// replicated scene-state entity, and every other sandbox loads toward that state. Operations run one at a time per
    /// sandbox, and sandboxes never wait on each other.</summary>
    internal sealed class SceneSystem
    {
        // Scene state words: main index, main load id, slot count, the main load id the scene owner has finished, then (load id, index,
        // physics, finished) per slot. A scene is marked finished in the tick that sends its scene objects.
        private const int StateHeader = 4, SlotWords = 4;
        // Isolated sandboxes give every scene its own physics world so they never touch another's.
        private const LocalPhysicsMode IsolatedPhysics = LocalPhysicsMode.Physics3D | LocalPhysicsMode.Physics2D;
        private static int             _placeholderSeq;

        private enum OpKind { Switch, Load, Unload }

        private sealed class Op
        {
            public OpKind                         Kind;
            public int                            Index, LoadId;
            public LocalPhysicsMode               Physics;
            public bool                           Startup, Loaded;
            public SandboxScene                   Target;
            public ISceneOperation                Load;
            public List<SandboxScene>             Old;
            public readonly List<ISceneOperation> Unloads = new();
            public NetworkSceneOperation          Info;
        }

        private struct Request
        {
            public OpKind           Kind;
            public int              Index;
            public LocalPhysicsMode Physics;
            public Scene            Scene;
        }

        private struct Slot { public int LoadId, Index, Physics, Finished; }

        private readonly NetworkSandbox       _sb;
        internal readonly NetworkSceneHandler Handler;
        internal bool IsSceneOwner { get; private set; }
        private readonly int _startScene;

        internal readonly List<SandboxScene> All       = new();
        internal readonly List<Scene>        SceneList = new();
        internal SandboxScene                Main;
        internal bool                        Ready, Switching;
        internal PhysicsScene                Physics;
        internal PhysicsScene2D              Physics2D;

        /// <summary>Proxies arriving now wait for the scene they will live in: during loading, while a
        /// follower is still in the last session's scene, and while one that knows the scene owner's scene
        /// has not loaded it yet.</summary>
        internal bool DeferProxies => !Ready || Switching || _readopt || (!IsSceneOwner && World.IsValidEntity(_remote) && !MatchesRemote());

        internal Scene MainScene => Main != null ? Main.Scene : default;

        internal bool IsBusy => !Ready || _op != null || _requests.Count > 0 ||
                                (!IsSceneOwner && World.IsValidEntity(_remote) && !MatchesRemote(additive: true));

        /// <summary>The main scene (and optionally every additive scene) is the one the scene owner's
        /// current state names. Read live, so a spawn that arrives with the scene owner's switch already
        /// waits for the new scene.</summary>
        private unsafe bool MatchesRemote(bool additive = false)
        {
            int* w     = (int*)World.StatePtr(_remote);
            int  words = w == null ? 0 : World.StateBytes(_remote) / 4;
            if (words < StateHeader || _foreign || Main.Index != w[0] || Main.LoadId != w[1])
                return false;
            if (!additive)
                return true;
            int slots = Math.Min(w[2], (words - StateHeader) / SlotWords), wanted = 0;
            for (int k = 0; k < slots; k++)
            {
                int id = w[StateHeader + k * SlotWords];
                if (id <= 0 || _failed.Contains(id))
                    continue;
                if (!HasAdditive(id))
                    return false;
                wanted++;
            }

            int have = 0;
            for (int i = 0; i < All.Count; i++)
                if (All[i].IsAdditive)
                    have++;
            return have == wanted;
        }

        private Op                      _op;
        private readonly Queue<Request> _requests = new();

        private NetickEntityId _state;
        private Slot[]         _slots;
        private int            _loadCounter, _pubIndex, _pubLoadId, _pubFinished = -1;

        private NetickEntityId        _remote;
        private bool                  _foreign, _synced, _readopt;
        private readonly HashSet<int> _failed = new();

        private static readonly List<NetworkEventsListener>  _listeners = new();
        private static readonly List<SingleInstanceEnforcer> _single    = new();

        internal SceneSystem(NetworkSandbox sandbox, NetworkSceneHandler handler, bool sceneOwner, int maxAdditive, int startScene)
        {
            _sb          = sandbox;
            Handler      = handler;
            IsSceneOwner = sceneOwner;
            _startScene  = startScene;
            _slots       = new Slot[Math.Max(0, maxAdditive)];
        }

        private NetickWorld World => _sb.World;

        /// <summary>The primary adopts the active scene; other scenes loaded outside Netick are left
        /// alone. An isolated scene owner loads its start scene; an isolated follower waits in an empty
        /// scene for the scene owner's state. With <paramref name="reload"/>, a session after another, no
        /// scene object keeps what the last session did to it: a scene owner loads its scene again at once,
        /// and a follower loads the scene owner's scene even if it is the one it is in. So does a primary in a
        /// listed scene that a primary shut down in.</summary>
        internal void Begin(bool reload = false)
        {
            if (IsSceneOwner)
            {
                _state = World.CreateEntity((StateHeader + SlotWords * _slots.Length) * 4, EntityTypes.SceneState, 0);
                if (!World.IsValidEntity(_state))
                    throw new InvalidOperationException("[Netick] could not create the scene state entity (MaxEntities).");
            }

            var active = SceneManager.GetActiveScene();
            if (_sb.IsPrimary && !Network.OwnsScene(active, _sb))
            {
                bool left = Network.TakeLeftBehind(active);
                Main   = Install(new SandboxScene { Scene = active, Index = Handler.GetSceneIndex(active), LoadId = 0 });
                reload |= left && ValidIndex(Main.Index);
                if (reload && IsSceneOwner && ValidIndex(Main.Index))
                    StartSwitch(Main.Index, 0, startup: true, leave: false);
                else if (reload && !IsSceneOwner)
                    _foreign = _readopt = true;
            }
            else
            {
                int start = IsSceneOwner ? (_startScene >= 0 ? _startScene : Handler.GetSceneIndex(active)) : -1;
                Main     = Install(Placeholder(IsSceneOwner && !ValidIndex(start) ? 0 : -1));
                _foreign = !IsSceneOwner;
                if (IsSceneOwner && ValidIndex(start))
                    StartSwitch(start, 0, startup: true, leave: false);
            }

            OnMainChanged();

            if (IsSceneOwner)
            {
                _pubIndex    = _op != null ? _op.Index : Main.Index;
                _pubLoadId   = 0;
                _pubFinished = -1;
                Publish();
            }
        }

        private void FinishStartup()
        {
            Ready = true;
            _sb.Sim.BeginStarts();   // the scenes' objects and the proxies that waited for them start together
            try
            {
                for (int i = 0; i < All.Count; i++)
                    if (!All[i].Processed)
                        ProcessScene(All[i], All[i].Scene.GetRootGameObjects());
                _sb.Sim.BindDeferred();
                if (IsSceneOwner)
                    PublishMainFinished();
            }
            finally
            {
                _sb.Sim.EndStarts();
            }

            _sb.NotifyStarted();
        }

        internal void Update()
        {
            if (!Ready)
            {
                if (_op != null)
                    Advance();
                else if (AllLoaded())
                    FinishStartup();
                if (!Ready)
                    return;
            }
            // Finishing an operation may start the next one in the same frame.
            for (int guard = 0; guard < 16; guard++)
            {
                if (_op == null && !StartNext())
                    return;
                if (!Advance())
                    return;
            }
        }

        private bool AllLoaded()
        {
            for (int i = 0; i < All.Count; i++)
                if (!All[i].Scene.IsValid() || !All[i].Scene.isLoaded)
                    return false;
            return true;
        }

        private bool StartNext() => IsSceneOwner ? StartRequest() : FollowSceneOwner();

        private bool Advance() => _op.Kind switch
        {
            OpKind.Switch => AdvanceSwitch(),
            OpKind.Load => AdvanceLoad(),
            _ => AdvanceUnload(),
        };

        internal void RequestSwitch(int index)
        {
            RequireSceneOwner();
            RequireIndex(index);
            _requests.Enqueue(new Request { Kind = OpKind.Switch, Index = index });
        }

        internal void RequestLoad(int index, LocalPhysicsMode physics)
        {
            RequireSceneOwner();
            RequireIndex(index);
            _requests.Enqueue(new Request { Kind = OpKind.Load, Index = index, Physics = physics });
        }

        internal void RequestUnload(Scene scene, int index)
        {
            RequireSceneOwner();
            _requests.Enqueue(new Request { Kind = OpKind.Unload, Scene = scene, Index = index });
        }

        private void RequireSceneOwner()
        {
            if (!IsSceneOwner)
                throw new InvalidOperationException($"[{_sb.Name}] only the scene owner can change scenes.");
        }

        private void RequireIndex(int index)
        {
            if (!ValidIndex(index))
                throw new ArgumentOutOfRangeException(nameof(index), $"Scene index {index} is not in the catalog (0..{Handler.SceneCount - 1}).");
        }

        private bool ValidIndex(int index) => index >= 0 && index < Handler.SceneCount;

        private bool StartRequest()
        {
            while (_requests.Count > 0)
            {
                var r = _requests.Dequeue();
                switch (r.Kind)
                {
                    case OpKind.Switch:
                        _pubIndex = r.Index;
                        _pubLoadId = ++_loadCounter;
                        Array.Clear(_slots, 0, _slots.Length);
                        Publish();
                        StartSwitch(r.Index, _pubLoadId, startup: false, leave: true);
                        return true;

                    case OpKind.Load:
                        int slot = Array.FindIndex(_slots, s => s.LoadId == 0);
                        if (slot < 0)
                        {
                            _sb.LogError($"Cannot load '{SceneName(r.Index)}': all {_slots.Length} additive scene slots are in use.");
                            continue;
                        }
                        int id = ++_loadCounter;
                        _slots[slot] = new Slot { LoadId = id, Index = r.Index, Physics = (int)r.Physics };
                        Publish();
                        StartLoad(r.Index, id, r.Physics);
                        return true;

                    default:
                        var target = FindAdditive(r.Scene, r.Index);
                        if (target == null)
                        {
                            _sb.LogWarning($"Unload ignored: '{(r.Scene.IsValid() ? r.Scene.name : SceneName(r.Index))}' is not an additive scene of this sandbox.");
                            continue;
                        }
                        StartUnload(target);
                        return true;
                }
            }

            return false;
        }

        private SandboxScene FindAdditive(Scene scene, int index)
        {
            for (int i = All.Count - 1; i >= 0; i--)
                if (All[i].IsAdditive && (scene.IsValid() ? All[i].Scene == scene : All[i].Index == index))
                    return All[i];
            return null;
        }

        private unsafe void Publish()
        {
            int* w = (int*)World.StatePtr(_state);
            if (w == null || World.StateBytes(_state) < (StateHeader + _slots.Length * SlotWords) * 4)
                throw new InvalidOperationException("The scene state entity does not fit its slots.");
            w[0] = _pubIndex;
            w[1] = _pubLoadId;
            w[2] = _slots.Length;
            w[3] = _pubFinished;
            for (int i = 0; i < _slots.Length; i++)
            {
                w[StateHeader + i * SlotWords]     = _slots[i].LoadId;
                w[StateHeader + i * SlotWords + 1] = _slots[i].Index;
                w[StateHeader + i * SlotWords + 2] = _slots[i].Physics;
                w[StateHeader + i * SlotWords + 3] = _slots[i].Finished;
            }
        }

        private void PublishMainFinished()
        {
            _pubFinished = _pubLoadId;
            Publish();
        }

        private void PublishFinished(int loadId)
        {
            int slot = Array.FindIndex(_slots, s => s.LoadId == loadId);
            if (slot < 0)
                return;
            _slots[slot].Finished = 1;
            Publish();
        }

        /// <summary>Follower, a client's simulation gate: the scene owner names a main scene it has not finished loading.</summary>
        internal unsafe bool SceneOwnerLoading
        {
            get
            {
                if (IsSceneOwner || !World.IsValidEntity(_remote))
                    return false;
                int* w = (int*)World.StatePtr(_remote);
                return w != null && World.StateBytes(_remote) >= StateHeader * 4 && w[3] != w[1];
            }
        }

        private unsafe bool SceneOwnerFinished(int loadId)
        {
            int* w     = World.IsValidEntity(_remote) ? (int*)World.StatePtr(_remote) : null;
            int  words = w == null ? 0 : World.StateBytes(_remote) / 4;
            if (words < StateHeader)
                return true;
            int slots = Math.Min(w[2], (words - StateHeader) / SlotWords);
            for (int k = 0; k < slots; k++)
                if (w[StateHeader + k * SlotWords] == loadId)
                    return w[StateHeader + k * SlotWords + 3] != 0;
            return true;
        }

        internal void OnStateEntity(NetickEntityId entity)
        {
            if (IsSceneOwner)
            {
                _sb.LogWarning("Ignoring another peer's scene state: this sandbox is the scene owner.");
                return;
            }

            if (World.IsValidEntity(_remote) && !_remote.Equals(entity))
                _sb.LogWarning("Two scene owners are publishing; following the newest.");
            _remote = entity;
        }

        internal void OnStateEntityGone(NetickEntityId entity)
        {
            if (!_remote.Equals(entity))
                return;
            _remote  = default;
            _foreign = true;   // the next scene owner's scene reloads even if it looks the same
            _synced  = false;
        }

        /// <summary>Take over as scene owner after a host migration. The old scene owner's scene
        /// state, which this sandbox now owns, publishes the scenes this sandbox has or is loading, so
        /// every follower converges on them. New load ids start in a range of this peer's own.</summary>
        internal void BecomeSceneOwner()
        {
            if (IsSceneOwner)
                return;
            IsSceneOwner = true;
            _requests.Clear();
            _failed.Clear();
            _state   = World.IsValidEntity(_remote) && World.IsStateOwner(_remote)
                ? _remote
                : World.CreateEntity((StateHeader + SlotWords * _slots.Length) * 4, EntityTypes.SceneState, 0);
            _remote  = default;
            _foreign = false;
            _synced  = false;
            _readopt = false;

            int top = (int)((_sb.Self & 0x3FFu) << 20), slot = 0;
            Array.Clear(_slots, 0, _slots.Length);
            for (int i = 0; i < All.Count; i++)
            {
                top = Math.Max(top, All[i].LoadId);
                if (All[i].IsAdditive && slot < _slots.Length)
                    _slots[slot++] = new Slot { LoadId = All[i].LoadId, Index = All[i].Index, Physics = (int)All[i].Physics, Finished = 1 };
            }

            if (_op != null && _op.Kind == OpKind.Switch)
            {
                Array.Clear(_slots, 0, _slots.Length);
                _pubIndex  = _op.Index;
                _pubLoadId = _op.LoadId;
            }
            else
            {
                if (_op != null && _op.Kind == OpKind.Load && !_op.Loaded && slot < _slots.Length)
                    _slots[slot] = new Slot { LoadId = _op.LoadId, Index = _op.Index, Physics = (int)_op.Physics };
                _pubIndex  = Main.Index;
                _pubLoadId = Main.LoadId;
            }

            _loadCounter = Math.Max(_loadCounter, Math.Max(top, _op != null ? _op.LoadId : 0));
            if (_pubLoadId < 0)
                _pubLoadId = ++_loadCounter;
            // Finished once its scene objects exist; a switch or startup still to process them marks it then.
            _pubFinished = !Ready || (_op != null && _op.Kind == OpKind.Switch && !_op.Loaded) ? -1 : _pubLoadId;
            if (World.IsValidEntity(_state))
                Publish();
        }

        private unsafe bool FollowSceneOwner()
        {
            if (!World.IsValidEntity(_remote))
                return false;
            int* w     = (int*)World.StatePtr(_remote);
            int  words = w == null ? 0 : World.StateBytes(_remote) / 4;
            if (words < StateHeader)
                return false;
            int index = w[0], loadId = w[1];
            int slots = Math.Min(w[2], (words - StateHeader) / SlotWords);

            if (_foreign || Main.Index != index || Main.LoadId != loadId)
            {
                // A scene of the scene owner's that we cannot load by index is followed in our empty scene as-is.
                if (index < 0 && Main.IsPlaceholder)
                {
                    if (_synced)
                        _sb.Sim.RemoveForSceneChange(despawnOwned: true);
                    Main.LoadId = loadId;
                    _foreign    = false;
                    MarkSynced();
                    return false;
                }

                if (_readopt)
                    Readopt();
                // Out of sync, what we own already belongs to the scene owner's current scene and moves
                // with us; in sync, the scene owner left our scene and what we own leaves with it.
                bool leave = _synced;
                _foreign = false;
                _synced  = false;
                StartSwitch(index, loadId, startup: false, leave);
                return true;
            }

            if (!_synced)
                MarkSynced();
            for (int i = 0; i < All.Count; i++)
            {
                if (!All[i].IsAdditive)
                    continue;
                bool wanted = false;
                for (int k = 0; k < slots && !wanted; k++)
                    wanted = w[StateHeader + k * SlotWords] == All[i].LoadId;
                if (!wanted)
                {
                    StartUnload(All[i]);
                    return true;
                }
            }

            for (int k = 0; k < slots; k++)
            {
                int id = w[StateHeader + k * SlotWords];
                if (id <= 0 || HasAdditive(id) || _failed.Contains(id))
                    continue;
                StartLoad(w[StateHeader + k * SlotWords + 1], id, (LocalPhysicsMode)w[StateHeader + k * SlotWords + 2]);
                return true;
            }

            if (_failed.Count > 0)
            {
                _published.Clear();
                for (int k = 0; k < slots; k++)
                    _published.Add(w[StateHeader + k * SlotWords]);
                _failed.IntersectWith(_published);
            }

            return false;
        }

        private static readonly HashSet<int> _published = new();

        // A primary follower after a session: the game may have changed scenes before joining the next. The
        // scene it is in now is replaced by the scene owner's, as a freshly started primary's would be, and
        // scenes it unloaded are forgotten.
        private void Readopt()
        {
            _readopt = false;
            for (int i = All.Count - 1; i >= 0; i--)
                if (!All[i].Scene.IsValid() || !All[i].Scene.isLoaded)
                {
                    All.RemoveAt(i);
                    SceneList.RemoveAt(i);
                }

            Scene active = SceneManager.GetActiveScene();
            if (OwnsScene(active) || Network.OwnsScene(active, _sb) || !active.IsValid())
            {
                if (All.Count == 0)
                    Main = Install(Placeholder(-1));
                else
                    Main = All[0];
                return;
            }

            var rec = new SandboxScene { Scene = active, Index = Handler.GetSceneIndex(active), LoadId = 0 };
            All.Insert(0, rec);
            SceneList.Insert(0, active);
            Main = rec;
        }

        private void MarkSynced()
        {
            _synced = true;
            if (Ready && !Switching)
                _sb.Sim.BindDeferred();
        }

        private bool HasAdditive(int loadId)
        {
            for (int i = 0; i < All.Count; i++)
                if (All[i].IsAdditive && All[i].LoadId == loadId)
                    return true;
            return false;
        }

        /// <summary>Replace the main scene. <paramref name="leave"/>: what this sandbox owns stays in the old
        /// scene (non-persistent objects are despawned). Proxies always move; their state owners decide.</summary>
        private void StartSwitch(int index, int loadId, bool startup, bool leave)
        {
            var op = new Op { Kind = OpKind.Switch, Index = index, LoadId = loadId, Startup = startup, Old = new List<SandboxScene>(All) };
            op.Load   = BeginLoad(index, new LoadSceneParameters(LoadSceneMode.Additive, _sb.IsPrimary ? LocalPhysicsMode.None : IsolatedPhysics));
            op.Info   = new NetworkSceneOperation(op.Load, default, index, SceneName(index), additive: false, load: true);
            _op       = op;
            Switching = true;

            // Scene objects leave with their scenes; the old scenes unload once the new one is in.
            // Objects spawned from here on, including in the Began callback, join the new scene.
            _sb.Sim.RemoveForSceneChange(leave);
            for (int i = 0; i < op.Old.Count; i++)
            {
                op.Old[i].Objects.Clear();
                int oldId = op.Old[i].LoadId;
                if (oldId != loadId)
                    _sb.Sim.DropUnboundScenes(id => id == oldId);
            }

            if (!startup)
                _sb.Events.SceneOperationBegan(op.Info);
        }

        private bool AdvanceSwitch()
        {
            var op = _op;
            if (!op.Loaded)
            {
                if (op.Load != null && !op.Load.IsDone)
                    return false;
                var  scene       = op.Load != null ? op.Load.Scene : default;
                bool placeholder = !scene.IsValid() || !scene.isLoaded;
                if (placeholder)
                {
                    if (op.Index >= 0)
                        _sb.LogError($"Scene '{SceneName(op.Index)}' failed to load; continuing in an empty scene.");
                    else if (op.Load == null)
                        _sb.LogWarning("The scene owner's scene is not in this sandbox's scene catalog; continuing in an empty scene.");
                }

                var rec = placeholder ? Placeholder(op.LoadId) : new SandboxScene { Scene = scene };
                rec.Index  = op.Index;
                rec.LoadId = op.LoadId;

                All.Clear();
                SceneList.Clear();
                Main = Install(rec);
                OnMainChanged();
                _sb.Sim.MoveObjectsInto(rec.Scene, op.Old);
                for (int i = 0; i < op.Old.Count; i++)
                {
                    DetachScene(op.Old[i]);
                    Network.DeactivateSceneRoots(op.Old[i].Scene);
                }
                _sb.Sim.BeginStarts();   // the scene's objects and the proxies that waited for it start together
                try
                {
                    ProcessScene(rec, rec.Scene.GetRootGameObjects());
                    Switching = false;
                    if (IsSceneOwner)
                        PublishMainFinished();
                    else
                        _synced = true;
                    if (Ready)
                        _sb.Sim.BindDeferred();
                }
                finally
                {
                    _sb.Sim.EndStarts();
                }

                for (int i = 0; i < op.Old.Count; i++)
                    op.Unloads.Add(Unload(op.Old[i]));
                op.Info   = new NetworkSceneOperation(op.Load, rec.Scene, op.Index, SceneName(op.Index), additive: false, load: true);
                op.Loaded = true;
            }

            for (int i = 0; i < op.Unloads.Count; i++)
                if (op.Unloads[i] != null && !op.Unloads[i].IsDone)
                    return false;

            _op = null;
            if (op.Startup)
            {
                FinishStartup();
                return true;
            }

            if (_sb.IsPrimary)
                Resources.UnloadUnusedAssets();   // what a single-mode load would do
            _sb.Events.SceneOperationDone(op.Info);
            return true;
        }

        private void StartLoad(int index, int loadId, LocalPhysicsMode physics)
        {
            var op = new Op { Kind = OpKind.Load, Index = index, LoadId = loadId, Physics = physics };
            op.Load = BeginLoad(index, new LoadSceneParameters(LoadSceneMode.Additive, physics));
            op.Info = new NetworkSceneOperation(op.Load, default, index, SceneName(index), additive: true, load: true);
            _op     = op;
            _sb.Events.SceneOperationBegan(op.Info);
        }

        private bool AdvanceLoad()
        {
            var op = _op;
            if (!op.Loaded)
            {
                if (op.Load != null && !op.Load.IsDone)
                    return false;
                var scene = op.Load != null ? op.Load.Scene : default;
                if (!scene.IsValid() || !scene.isLoaded)
                {
                    _op = null;
                    _sb.LogError($"Additive scene '{SceneName(op.Index)}' failed to load.");
                    if (IsSceneOwner)
                    {
                        int slot = Array.FindIndex(_slots, s => s.LoadId == op.LoadId);
                        if (slot >= 0)
                        {
                            _slots[slot] = default;
                            Publish();
                        }
                    }
                    else
                        _failed.Add(op.LoadId);
                    _sb.Events.SceneOperationDone(op.Info);
                    return true;
                }

                var rec   = Install(new SandboxScene { Scene = scene, Index = op.Index, LoadId = op.LoadId, IsAdditive = true, Physics = op.Physics });
                var roots = scene.GetRootGameObjects();
                ProcessScene(rec, roots);
                // An isolated sandbox has one physics world per scene; content that asked for none joins
                // the main scene's, exactly as it shares the default physics scene in the primary.
                if (!_sb.IsPrimary && op.Physics == LocalPhysicsMode.None && Main.Scene.IsValid())
                {
                    rec.MergedRoots = new List<GameObject>(roots);
                    for (int i = 0; i < roots.Length; i++)
                        if (roots[i] != null)
                            SceneManager.MoveGameObjectToScene(roots[i], Main.Scene);
                }

                op.Info   = new NetworkSceneOperation(op.Load, scene, op.Index, SceneName(op.Index), additive: true, load: true);
                op.Loaded = true;
                if (IsSceneOwner)
                    PublishFinished(op.LoadId);
            }

            // A follower is done once the scene owner is too: its scene objects arrive in one tick with its mark.
            if (!IsSceneOwner && !SceneOwnerFinished(op.LoadId))
                return false;
            _op = null;
            _sb.Events.SceneOperationDone(op.Info);
            return true;
        }

        private void StartUnload(SandboxScene rec)
        {
            if (IsSceneOwner)
            {
                int slot = Array.FindIndex(_slots, s => s.LoadId == rec.LoadId);
                if (slot >= 0)
                {
                    _slots[slot] = default;
                    Publish();
                }
            }

            var op = new Op { Kind = OpKind.Unload, Index = rec.Index, LoadId = rec.LoadId, Target = rec };
            _op = op;

            var wave = new List<NetworkObject>(rec.Objects.Count);
            foreach (var no in rec.Objects.Values)
                if (no != null && no.Alive)
                    wave.Add(no);
            _sb.Sim.RemoveObjects(wave);
            rec.Objects.Clear();
            if (_op != op)
                return;
            _sb.Sim.DropUnboundScenes(id => id == rec.LoadId);
            DetachScene(rec);
            if (rec.MergedRoots != null)
                foreach (var root in rec.MergedRoots)
                    if (root != null)
                        Object.Destroy(root);

            int at = All.IndexOf(rec);
            if (at >= 0)
            {
                All.RemoveAt(at);
                SceneList.RemoveAt(at);
            }

            op.Unloads.Add(Unload(rec));
            op.Info = new NetworkSceneOperation(op.Unloads[0], rec.Scene, rec.Index, SceneName(rec.Index), additive: true, load: false);
            _sb.Events.SceneOperationBegan(op.Info);
        }

        private bool AdvanceUnload()
        {
            var op = _op;
            if (op.Unloads[0] != null && !op.Unloads[0].IsDone)
                return false;
            _op = null;
            _sb.Events.SceneOperationDone(op.Info);
            return true;
        }

        private void DetachScene(SandboxScene rec)
        {
            if (rec.MergedRoots != null)
                for (int i = 0; i < rec.MergedRoots.Count; i++)
                    DetachSceneRoot(rec.MergedRoots[i]);
            else if (rec.Scene.IsValid() && rec.Scene.isLoaded)
            {
                GameObject[] roots = rec.Scene.GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                    DetachSceneRoot(roots[i]);
            }

            _listeners.Clear();
        }

        private void DetachSceneRoot(GameObject root)
        {
            if (root == null)
                return;
            root.GetComponentsInChildren(true, _listeners);
            for (int k = 0; k < _listeners.Count; k++)
                if (_listeners[k].GetComponentInParent<NetworkObject>(true) == null)
                    _sb.Events.Unsubscribe(_listeners[k]);
            _sb.DetachBehavioursOf(root);
            _sb.LocalBodies.DetachOf(root);
        }

        private void ProcessScene(SandboxScene rec, GameObject[] roots)
        {
            rec.Processed = true;
            if (!_sb.IsPrimary)
                DestroySingleInstances(roots);
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i] == null)
                    continue;
                roots[i].GetComponentsInChildren(true, _listeners);
                for (int k = 0; k < _listeners.Count; k++)
                    if (_listeners[k].GetComponentInParent<NetworkObject>(true) == null && (_sb.IncludeInactiveObjects || _listeners[k].gameObject.activeInHierarchy))
                        _sb.Events.Subscribe(_listeners[k]);
                _sb.AttachBehavioursOf(roots[i], activeOnly: !_sb.IncludeInactiveObjects);
                _sb.LocalBodies.AttachOf(roots[i]);
            }

            _listeners.Clear();
            if (rec.LoadId >= 0)
                RegisterSceneObjects(rec, roots);
            for (int i = 0; i < roots.Length; i++)
                _sb.HideHierarchy(roots[i]);
        }

        /// <summary>The scene owner networks each scene object, the inactive ones only with IncludeInactiveObjects; others
        /// keep theirs inactive until its state arrives, so destroyed or uninterested objects never appear.</summary>
        private void RegisterSceneObjects(SandboxScene rec, GameObject[] roots)
        {
            var register = new List<NetworkObject>();
            var scratch  = new List<NetworkObject>();
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i] == null)
                    continue;
                roots[i].GetComponentsInChildren(true, scratch);
                for (int k = 0; k < scratch.Count; k++)
                {
                    var no = scratch[k];
                    if ((!no.gameObject.activeInHierarchy && !_sb.IncludeInactiveObjects) || _sb.Sim.IsPrefabTemplate(no))
                        continue;
                    if (!no.IsSceneObject)
                    {
                        if (no.Sandbox == null)
                            _sb.LogWarning($"'{no.name}' in scene '{rec.Scene.name}' has no scene object id, so it is not networked: save the scene, or spawn it with NetworkInstantiate.", no);
                        continue;
                    }

                    if (rec.Objects.TryGetValue(no.SceneId, out var other))
                    {
                        _sb.LogError($"'{no.name}' and '{other.name}' in scene '{rec.Scene.name}' share scene object id " +
                                     $"{no.SceneId}; '{no.name}' is not networked. Run Tools > Netick > Register Scene Objects.");
                        continue;
                    }

                    rec.Objects[no.SceneId] = no;
                    register.Add(no);
                }
            }

            for (int i = 0; i < register.Count; i++)
            {
                if (IsSceneOwner)
                    _sb.Sim.RegisterSceneObject(register[i], rec.LoadId);
                else if (register[i].gameObject.activeSelf)
                {
                    register[i].gameObject.SetActive(false);
                    (rec.Deactivated ??= new List<NetworkObject>()).Add(register[i]);
                }
            }

            if (!IsSceneOwner)
            {
                _sb.Sim.BeginStarts();
                try
                {
                    for (int i = 0; i < register.Count; i++)
                        _sb.Sim.TryBindScene(register[i], new SceneObjectKey(rec.LoadId, register[i].SceneId));
                }
                finally
                {
                    _sb.Sim.EndStarts();
                }
            }
        }

        internal bool TryGetPending(SceneObjectKey key, out NetworkObject no)
        {
            no = null;
            if (DeferProxies)
                return false;
            for (int i = 0; i < All.Count; i++)
                if (All[i].LoadId == key.LoadId && All[i].Objects.TryGetValue(key.ObjectId, out no) && no != null && !no.Alive)
                    return true;
            no = null;
            return false;
        }

        private static void DestroySingleInstances(GameObject[] roots)
        {
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i] == null)
                    continue;
                roots[i].GetComponentsInChildren(true, _single);
                for (int k = 0; k < _single.Count; k++)
                {
                    var go = _single[k].gameObject;
                    go.SetActive(false);
                    Object.Destroy(go);
                }
            }

            _single.Clear();
        }

        internal void OnUnitySceneLoaded(Scene scene)
        {
            if (_sb.IsPrimary || _op == null || _op.Load == null)
                return;
            if (_op.Load.Scene == scene)
                DestroySingleInstances(scene.GetRootGameObjects());
        }

        /// <summary>Includes a scene still loading, so its objects' Awake/Start can find their sandbox.</summary>
        internal bool OwnsScene(Scene scene)
        {
            for (int i = 0; i < All.Count; i++)
                if (All[i].Scene == scene)
                    return true;
            return _op != null && _op.Load != null && !_op.Loaded && _op.Load.Scene == scene;
        }

        internal void Shutdown()
        {
            if (_op != null && _op.Load != null && !_op.Loaded && !_sb.IsPrimary)
                Network.UnloadWhenLoaded(_op.Load);
            _op = null;
            _requests.Clear();

            if (_sb.IsPrimary)
            {
                // Scene objects deactivated while waiting for state return to their authored state; the next primary loads these scenes again.
                for (int i = 0; i < All.Count; i++)
                {
                    if (All[i].Deactivated != null)
                        for (int k = 0; k < All[i].Deactivated.Count; k++)
                        {
                            var no = All[i].Deactivated[k];
                            if (no != null && !no.Alive)
                                no.gameObject.SetActive(true);
                        }

                    Network.LeaveBehind(All[i].Scene);
                }

                return;
            }

            for (int i = 0; i < All.Count; i++)
            {
                Network.DeactivateSceneRoots(All[i].Scene);
                Unload(All[i]);
            }

            All.Clear();
            SceneList.Clear();
        }

        private SandboxScene Install(SandboxScene rec)
        {
            All.Add(rec);
            SceneList.Add(rec.Scene);
            return rec;
        }

        private SandboxScene Placeholder(int loadId)
        {
            var scene = SceneManager.CreateScene($"{_sb.Name} #{++_placeholderSeq}",
                                                 new CreateSceneParameters(_sb.IsPrimary ? LocalPhysicsMode.None : IsolatedPhysics));
            return new SandboxScene { Scene = scene, Index = -1, LoadId = loadId, IsPlaceholder = true };
        }

        private void OnMainChanged()
        {
            Physics   = Main.Scene.GetPhysicsScene();
            Physics2D = Main.Scene.GetPhysicsScene2D();
            if (_sb.IsPrimary && Main.Scene.IsValid() && Main.Scene.isLoaded && SceneManager.GetActiveScene() != Main.Scene)
                SceneManager.SetActiveScene(Main.Scene);
        }

        private ISceneOperation BeginLoad(int index, LoadSceneParameters parameters)
        {
            if (!ValidIndex(index))
                return null;
            try
            {
                return Handler.LoadSceneAsync(index, parameters);
            }
            catch (Exception e)
            {
                _sb.LogException(e, Handler);
                return null;
            }
        }

        private ISceneOperation Unload(SandboxScene rec)
        {
            if (!rec.Scene.IsValid() || !rec.Scene.isLoaded)
                return null;
            if (rec.IsPlaceholder)
                return BuildSceneOperation.Unload(rec.Scene);
            try
            {
                return Handler.UnloadSceneAsync(rec.Scene);
            }
            catch (Exception e)
            {
                _sb.LogException(e, Handler);
                return BuildSceneOperation.Unload(rec.Scene);
            }
        }

        internal string SceneName(int index) => ValidIndex(index) ? Handler.GetSceneName(index) : null;

        internal static unsafe SceneObjectKey ReadKey(NetickWorld world, NetickEntityId entity)
        {
            int* k = Simulation.EntityHeader(world, entity, Simulation.SceneHeaderWords);
            return k == null ? default : new SceneObjectKey(k[0], k[1]);
        }

        internal static unsafe void WriteKey(NetickWorld world, NetickEntityId entity, int loadId, int objectId)
        {
            int* k = Simulation.EntityHeader(world, entity, Simulation.SceneHeaderWords);
            if (k == null)
                return;
            k[0] = loadId;
            k[1] = objectId;
        }
    }
}
