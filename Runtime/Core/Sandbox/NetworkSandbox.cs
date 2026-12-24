using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.SceneManagement;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    /// <summary>One network instance: a core world, the simulation that steps it, and the game's API to them. A host, a
    /// server, a client or a peer is a sandbox, and one process can run several, each with its own scenes and
    /// objects.</summary>
    [AddComponentMenu("Netick/Network Sandbox")]
    [DisallowMultipleComponent]
    public sealed partial class NetworkSandbox : MonoBehaviour, IDisposable, ITransportHost
    {
        /// <summary>Display name and log prefix. Defaults to the mode and local peer; once set, it stops following the peer id.</summary>
        public string Name { get => _name; set => (_name, _derivedName) = (value, false); }

        private string _name;
        /// <summary>Human-readable topology label (Host / Client / P2P Peer).</summary>
        public string Mode { get; private set; }

        public NetworkStartMode StartMode { get; private set; }
        public bool             IsServer  { get; private set; }
        public bool             IsClient  => !IsServer;
        /// <summary>Has a local player: a host, client, peer or single player. A dedicated server, replay or spectator has none.</summary>
        public bool             IsPlayer  => (StartMode is NetworkStartMode.Host or NetworkStartMode.Client or NetworkStartMode.Peer or NetworkStartMode.SinglePlayer) && !IsSpectator;
        /// <summary>Started as a single player: a server with no transport, so no other member ever joins.</summary>
        public bool             IsOffline => StartMode == NetworkStartMode.SinglePlayer;
        /// <summary>This sandbox's peer id. Invalid while a member started without one waits for the session host to give it one.</summary>
        public NetworkPlayerId  LocalPeer => _awaitingPeerId ? NetworkPlayerId.Invalid : NetworkPlayerId.FromNative(Self);
        /// <summary>The port this sandbox's transport listens on; 0 when it only dials.</summary>
        public int              Port      => _launch?.Port ?? 0;

        internal uint Self => _config.LocalPeer;

        internal bool IsLocalPeer(NetworkPlayerId peer) => peer.IsValid && peer == LocalPeer;

        /// <summary>A server that is also a player: the host of a host-client session.</summary>
        public bool IsHost => IsServer && IsPlayer;

        /// <summary>The member the session's settings, scenes and scene objects come from: the server, or in peer-to-peer the room's
        /// owner. Only it changes scenes. Host migration hands it on.</summary>
        public bool IsSessionHost => IsServer || _sessionHost || (_scenes != null && _scenes.IsSceneOwner);

        /// <summary>Connected to at least one other member of the session; for a client, to its server.</summary>
        public bool IsConnected => ConnectionCount > 0;

        /// <summary>False once shut down: the underlying world is gone, don't touch it.</summary>
        public bool IsRunning { get; private set; }

        /// <summary>Its shutdown has begun, or is due at the end of this frame; true from then on.</summary>
        public bool IsTerminated => !IsRunning || _shutdownRequested;
        /// <summary>The initial scenes are processed and <see cref="NetworkCallbacks.OnStartup"/> has fired.</summary>
        public bool IsStarted    { get; private set; }

        /// <summary>Use this to associate game data with the sandbox.</summary>
        public object UserObject { get; set; }

        /// <summary>The session's core world; invalid while a client awaits its session (<see cref="IsAwaitingSession"/>) and after it ends.</summary>
        public NetickWorld World { get; private set; }

        // This sandbox's own world exists: it resets World when disposing it, so the id alone tells.
        internal bool HasWorld => !World.Id.IsNull;

        /// <summary>The transport this sandbox was started with; null for one that has none, such as single player.</summary>
        public INetworkTransport Transport => _given;

        /// <summary>Simulated network conditions on this sandbox's connections, both ways; null without a transport. Changes apply at once.</summary>
        public NetworkConditions NetworkConditions
        {
            get => _simulated?.Conditions;
            set
            {
                if (_simulated != null)
                {
                    _simulated.Conditions        = value;
                    _conditionsFromEditorDefault = false;
                }
            }
        }

        private INetworkTransport  _given;
        private SimulatedTransport _simulated;
        private bool               _conditionsFromEditorDefault;

        // Ticks are on this peer's clock: a predicting client runs the server's ahead; in peer-to-peer a tick means nothing to another peer.

        public float TickRate { get; set; } = 60f;

        /// <summary>Seconds per tick.</summary>
        public float FixedDeltaTime => 1f / TickRate;

        /// <summary><see cref="FixedDeltaTime"/> multiplied by Unity's Time.timeScale.</summary>
        public float ScaledFixedDeltaTime => FixedDeltaTime * Time.timeScale;

        /// <summary>Seconds since the last frame: Unity's Time.deltaTime, for NetworkUpdate and NetworkRender.</summary>
        public float DeltaTime { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Time.deltaTime; }

        /// <summary>In NetworkFixedUpdate the tick being simulated, resimulations included; elsewhere the latest simulated tick.</summary>
        public Tick Tick => _sim.CurrentSimTick;

        /// <summary>The newest tick simulated: a predicting client's prediction target, even mid-resimulation; elsewhere <see cref="Tick"/>.</summary>
        public Tick PredictedTick => _sim.SteppedTick;

        /// <summary>On a host-client session's client, the newest server tick it holds (Invalid before any); elsewhere <see cref="Tick"/>.</summary>
        public Tick AuthoritativeTick => IsClient && StartMode == NetworkStartMode.Client ? HostTick : Tick;

        /// <summary>How far this frame is between the last tick and the next, 0 to 1.</summary>
        public float LocalAlpha => IsRunning && HasWorld && World.TryGetClock(out NetickClock clock) ? clock.Alpha : 0f;

        /// <summary><see cref="Tick"/> in seconds; in NetworkRender, the moment between the two ticks it shows.</summary>
        public float NetworkTime => (float)NetworkTimeAsDouble;

        public double NetworkTimeAsDouble => (IsRendering ? Tick.Value - 1 + LocalAlpha : Tick.Value) * (double)FixedDeltaTime;

        /// <summary>This peer's own simulation as a timeline: the last two ticks at <see cref="LocalAlpha"/>.</summary>
        public LocalInterpolation LocalInterpolation { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _localInterpolation ??= new LocalInterpolation(this); }

        /// <summary>On a client of a host-client session, the server's state as it draws it; <c>For(obj)</c> gives an object's timeline.</summary>
        public RemoteInterpolation RemoteInterpolation { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _remoteInterpolation ??= new RemoteInterpolation(this); }

        /// <summary>Seconds a client shows the server's state behind the newest it holds (<c>RemoteInterpolation.BufferTime</c>); else 0.</summary>
        public float InterpolationDelay { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => RemoteInterpolation.BufferTime; }

        private LocalInterpolation  _localInterpolation;
        private RemoteInterpolation _remoteInterpolation;

        /// <summary>Inside NetworkFixedUpdate: the first new tick of this frame. A frame can run several, and a resimulated tick is never first.</summary>
        public bool IsFirstNetworkFixedUpdateCall => _sim.FirstForwardTick;

        /// <summary>Inside NetworkFixedUpdate: the last new tick of this frame.</summary>
        public bool IsLastNetworkFixedUpdateCall => _sim.LastForwardTick;

        public float TickToTime(Tick tick)     => tick.Value * FixedDeltaTime;
        public float TickToTime(float ticks)   => ticks * FixedDeltaTime;
        public Tick  TimeToTick(float seconds) => (int)(seconds * TickRate);

        /// <summary>A timer ending <paramref name="seconds"/> from now, rounded up to ticks. Start it where the object's state is written: its state owner,
        /// or a predicting client's NetworkFixedUpdate. <paramref name="usePredictedTiming"/> false starts it at <see cref="AuthoritativeTick"/>.</summary>
        public NetworkTimer StartTimer(float seconds, bool usePredictedTiming = true)
            => NetworkTimer.Start(usePredictedTiming && !OwnClock ? Tick : AuthoritativeTick, seconds, TickRate);

        // A client that does not predict runs a clock of its own, so the timers it reads are on the server's.
        private bool OwnClock => IsClient && StartMode == NetworkStartMode.Client && !HasPrediction;

        internal double TimerNow(bool predicted) => !predicted || OwnClock ? AuthoritativeTick.Value : IsRendering ? Tick.Value - 1 + LocalAlpha : Tick.Value;

        internal double TimerNow(NetworkObject obj)
        {
            if (obj.IsReplay && Replay.IsPlaying)
                return Replay.SampleTick.Value + Replay.Alpha;
            if (obj.UsesLocalTimeline && !OwnClock)
                return TimerNow(predicted: true);
            if (IsRendering && RemoteInterpolation.For(obj) is { HasSnapshots: true } shown)
                return shown.Ticks;
            long source = SourceConnection(obj.StateOwner.Native);
            Tick newest = source != NetickWorld.InvalidConnection ? World.ConnectionTick(source) : Tick.Invalid;
            return newest.IsValid ? newest.Value : AuthoritativeTick.Value;
        }

        /// <summary>This sandbox's callbacks as C# events; a listener that is not discovered automatically subscribes there too.</summary>
        public NetworkCallbacks Events { get; private set; }

        /// <summary>Running figures: this sandbox's and its session host's time per tick, resimulations, and what each part of the frame takes.</summary>
        public NetworkMonitor Monitor { get; private set; }

        /// <summary>Advance this sandbox one frame. <see cref="Network"/> does it every frame; call it only to drive a sandbox by hand.</summary>
        public void UpdateFrame(float deltaTime) => FrameUpdate(deltaTime);

        /// <summary>Stop this sandbox: at the frame's end from inside its callbacks, else at once. Only the primary sandbox keeps its scenes.</summary>
        public void Shutdown()
        {
            if (IsRunning && _inFrame)
                _shutdownRequested = true;
            else if (IsRunning)
                Stop("Stopped.");
        }

        private void Stop(string message)
        {
            (IsRunning, _shutdownRequested) = (false, false);
            Events.Shutdown();
            // Objects go first so NetworkDestroy reads state. Every step runs even if one threw: else the sandbox keeps its port and Network slot.
            Attempt(static sb =>
            {
                sb.LocalBodies.Clear();
                if (sb.HasWorld)
                    sb._sim.TeardownObjects();
            });
            Attempt(static sb =>
            {
                if (sb._transport != null && !sb.IsLeaving)
                    sb.SayGoodbye();
                sb._transport?.Stop();
            });
            Attempt(static sb =>
            {
                sb.Recorder.Release();
                sb.Replay.Close();
                sb._kickData.Free();
                sb._conns.Free();
                sb._refusalData.Free();
                sb.ReleaseTransfers();
                sb._sim?.ReleaseInputs();
                sb.World.Dispose();
                sb.World = default;
                sb.Events.Clear();
                sb._hidden.ShowAll();
                sb._scenes?.Shutdown();
            });
            LogLifecycle(message);
            Network.OnShutdown(this);
            if (!_destroyed)
                Destroy(gameObject);
        }

        public void Dispose() => Shutdown();

        private void Attempt(Action<NetworkSandbox> step)
        {
            try
            {
                step(this);
            }
            catch (Exception e)
            {
                LogException(e);
            }
        }

        /// <summary>Before and after each tick's NetworkFixedUpdate pass, resimulations included (<see cref="IsResimulating"/>).</summary>
        public event Action OnBeforeNetworkFixedUpdate { add => _sim.BeforeFixedUpdate += value; remove => _sim.BeforeFixedUpdate -= value; }
        public event Action OnAfterNetworkFixedUpdate { add => _sim.AfterFixedUpdate += value; remove => _sim.AfterFixedUpdate -= value; }

        /// <summary>Before and after the frame's NetworkUpdate pass.</summary>
        public event Action OnBeforeNetworkUpdate { add => _sim.BeforeUpdate += value; remove => _sim.BeforeUpdate -= value; }
        public event Action OnAfterNetworkUpdate { add => _sim.AfterUpdate += value; remove => _sim.AfterUpdate -= value; }

        /// <summary>Before and after the frame's NetworkRender pass.</summary>
        public event Action OnBeforeNetworkRender { add => _sim.BeforeRender += value; remove => _sim.BeforeRender -= value; }
        public event Action OnAfterNetworkRender { add => _sim.AfterRender += value; remove => _sim.AfterRender -= value; }

        /// <summary>Call <paramref name="action"/> before, or after, one exact behaviour type's NetworkFixedUpdates in each tick, resimulations
        /// included. A pass running none of them skips it; the type need not override the callback. Hooks last the sandbox's life.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RunBeforeAllNetworkFixedUpdates(Type behaviourType, Action<BehaviourCallbackContext> action) => HooksToAdd(behaviourType).BeforeFixedUpdate += action;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RunAfterAllNetworkFixedUpdates(Type behaviourType, Action<BehaviourCallbackContext> action) => HooksToAdd(behaviourType).AfterFixedUpdate += action;

        /// <summary>The same for the frame's NetworkUpdate; see <see cref="RunBeforeAllNetworkFixedUpdates"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RunBeforeAllNetworkUpdates(Type behaviourType, Action<BehaviourCallbackContext> action) => HooksToAdd(behaviourType).BeforeUpdate += action;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RunAfterAllNetworkUpdates(Type behaviourType, Action<BehaviourCallbackContext> action) => HooksToAdd(behaviourType).AfterUpdate += action;

        /// <summary>The same for the frame's NetworkRender; see <see cref="RunBeforeAllNetworkFixedUpdates"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RunBeforeAllNetworkRenders(Type behaviourType, Action<BehaviourCallbackContext> action) => HooksToAdd(behaviourType).BeforeRender += action;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RunAfterAllNetworkRenders(Type behaviourType, Action<BehaviourCallbackContext> action) => HooksToAdd(behaviourType).AfterRender += action;

        /// <summary>The number <paramref name="behaviourType"/>'s network callbacks run at, lower first (see <see cref="ExecutionOrder"/>);
        /// 0 for a type that is not a NetickBehaviour.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetBehaviourOrder(Type behaviourType) => ExecutionOrders.Of(behaviourType);

        internal BehaviourHooks HooksOf(Type behaviourType)
        {
            if (!_behaviourHooks.TryGetValue(behaviourType, out BehaviourHooks hooks))
                _behaviourHooks[behaviourType] = hooks = new BehaviourHooks();
            return hooks;
        }

        private BehaviourHooks HooksToAdd(Type behaviourType)
        {
            if (behaviourType == null)
                throw new ArgumentNullException(nameof(behaviourType));
            if (behaviourType.IsAbstract || !typeof(NetickBehaviour).IsAssignableFrom(behaviourType))
                throw new ArgumentException($"{behaviourType.Name} is not a type of behaviour an object can have.", nameof(behaviourType));
            return HooksOf(behaviourType);
        }

        /// <summary>A predicting client, each frame: around its rollback to server state, and after resimulating to <see cref="PredictedTick"/>.</summary>
        public event Action OnBeforeRollback { add => _sim.BeforeRollback += value; remove => _sim.BeforeRollback -= value; }
        public event Action OnAfterRollback { add => _sim.AfterRollback += value; remove => _sim.AfterRollback -= value; }
        public event Action OnAfterResimulation { add => _sim.AfterResimulation += value; remove => _sim.AfterResimulation -= value; }

        /// <summary>Networked objects currently known to this instance (owned and proxies).</summary>
        public int ObjectCount => _sim.ObjectCount;

        public event Action<NetworkObject> OnPredictedSpawnConfirmed { add => _sim.OnPredictedSpawnConfirmed += value; remove => _sim.OnPredictedSpawnConfirmed -= value; }
        public event Action<NetworkObject> OnPredictedSpawnRejected { add => _sim.OnPredictedSpawnRejected += value; remove => _sim.OnPredictedSpawnRejected -= value; }

        /// <summary>Instantiate a registered prefab, owned by this peer, into the main scene. An authoritative server ignores a client's spawns. NetworkAwake
        /// runs at once, NetworkStart at the end of the tick (of the next one outside a tick), and it ticks from the tick after. <paramref name="inputOwner"/>
        /// drives it from before its NetworkStart on every peer; not in peer-to-peer, where a peer's first Player Object spawned while it has none
        /// is its player object.
        /// <para>With a <paramref name="predictionKey"/>, a predicting client spawns at once from input-driven NetworkFixedUpdate, and the server's
        /// call with the same key confirms it. Keys are unique per tick; resimulating the same tick and key returns the existing object.</para></summary>
        public NetworkObject NetworkInstantiate(NetworkObject prefab, Vector3 position = default, Quaternion rotation = default, NetworkPlayerId inputOwner = default, ulong? predictionKey = null)
        {
            CheckHasPeerId();
            CheckPlays();
            if (predictionKey.HasValue)
            {
                if (inputOwner.IsValid)
                    throw new ArgumentException("A spawn with a prediction key has no input owner.", nameof(inputOwner));
                return _sim.SpawnPredicted(prefab, predictionKey.Value, position, rotation);
            }

            if (StartMode == NetworkStartMode.Peer)
            {
                if (inputOwner.IsValid)
                    throw new ArgumentException(NoInputOwnersInP2P, nameof(inputOwner));
                if (prefab != null && prefab.IsPlayerObject && !HasLivePlayerObject(LocalPeer))
                    inputOwner = LocalPeer;   // its player object: recorded as its input owner, so every peer agrees
            }

            CheckDrives(inputOwner);
            return _sim.Spawn(prefab, position, rotation, inputOwner);
        }

        internal const string NoInputOwnersInP2P = "A peer-to-peer session has no input owners to set: a peer reads its own input on the objects it owns " +
                                                   "(FetchInput), and its player object is the first Player Object it spawns.";

        /// <summary>As <see cref="NetworkInstantiate(NetworkObject, Vector3, Quaternion, NetworkPlayerId, ulong?)"/>, for a root.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkObject NetworkInstantiate(GameObject prefab, Vector3 position = default, Quaternion rotation = default, NetworkPlayerId inputOwner = default, ulong? predictionKey = null)
            => NetworkInstantiate(PrefabObject(prefab), position, rotation, inputOwner, predictionKey);

        /// <summary>Instantiate the registered prefab <paramref name="prefab"/> is on and return the new object's first component of type T.</summary>
        public T NetworkInstantiate<T>(T prefab, Vector3 position = default, Quaternion rotation = default, NetworkPlayerId inputOwner = default, ulong? predictionKey = null) where T : MonoBehaviour
        {
            NetworkObject spawned = NetworkInstantiate(PrefabObject(prefab != null ? prefab.gameObject : null), position, rotation, inputOwner, predictionKey);
            return spawned != null ? spawned.GetComponentInChildren<T>(true) : null;
        }

        private static NetworkObject PrefabObject(GameObject prefab)
        {
            NetworkObject root = prefab != null ? prefab.transform.root.GetComponent<NetworkObject>() : null;
            if (prefab != null && root == null)
                throw new ArgumentException($"'{prefab.name}' is not a network prefab: its root has no NetworkObject.", nameof(prefab));
            return root;
        }

        /// <summary>Every object in this sandbox, owned and proxies, by <see cref="NetworkObject.Id"/>.</summary>
        public NetworkObjectTable Objects { get; } = new NetworkObjectTable();

        /// <summary>The object with this <see cref="NetworkObject.Id"/>; null if none.</summary>
        public NetworkObject GetObject(int id) => Objects.TryGetValue(id, out NetworkObject obj) ? obj : null;

        /// <summary>The object with this <see cref="NetworkObject.Id"/>, if it is on this peer.</summary>
        public bool TryGetObject(int id, out NetworkObject obj) => Objects.TryGetValue(id, out obj);

        /// <summary>Fill <paramref name="behaviours"/> with every behaviour of type T on this sandbox's objects. T may be a base class or an interface.
        /// Reads only the behaviours of matching types.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void GetBehavioursOfType<T>(List<T> behaviours) where T : class => _behavioursByType.Collect(behaviours);

        /// <summary>Every behaviour of type T on this sandbox's objects, in a new list; on a path that repeats, pass a list of your own instead.</summary>
        public List<T> GetBehavioursOfType<T>() where T : class
        {
            var behaviours = new List<T>(10);
            _behavioursByType.Collect(behaviours);
            return behaviours;
        }

        private readonly BehaviourIndex _behavioursByType = new BehaviourIndex();

        /// <summary>A registered prefab, by its key or its name; null if none has it.</summary>
        public NetworkObject GetPrefab(string prefabName) => _sim.GetPrefab(prefabName);

        /// <summary>Spawn and show a prefab not in the prefab list (AssetBundle, Addressables, code). Every peer registers it with the same key (null:
        /// its name), in any order; objects that arrived before appear now. It stays until <see cref="UnregisterPrefab"/>.</summary>
        public void RegisterPrefab(NetworkObject prefab, string key = null)
        {
            if (prefab == null)
                throw new ArgumentNullException(nameof(prefab));
            _sim.RegisterPrefab(prefab, key ?? prefab.name);
        }

        /// <summary>Register the prefab <paramref name="prefab"/> is the root of; see <see cref="RegisterPrefab(NetworkObject, string)"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RegisterPrefab(GameObject prefab, string key = null) => RegisterPrefab(prefab != null ? prefab.GetComponent<NetworkObject>() : null, key);

        /// <summary>Undo <see cref="RegisterPrefab(NetworkObject, string)"/> before unloading; instances stay. False for an unknown key.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool UnregisterPrefab(string key) => _sim.UnregisterPrefab(key);

        /// <summary>Destroy the free instances a prefab's pool holds and stop pooling it.</summary>
        public void DestroyPool(NetworkObject prefab)
        {
            if (prefab == null)
                throw new ArgumentNullException(nameof(prefab));
            _sim.DestroyPool(prefab);
        }

        /// <summary>Destroy the pool of the prefab <paramref name="prefab"/> is the root of; see <see cref="DestroyPool(NetworkObject)"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DestroyPool(GameObject prefab) => DestroyPool(prefab != null ? prefab.GetComponent<NetworkObject>() : null);

        internal void CheckDrives(NetworkPlayerId peer)
        {
            if (IsSpectating(peer))
                throw new InvalidOperationException($"Peer {peer} is a spectator, which provides no input.");
        }

        private void CheckPlays()
        {
            if (IsSpectator)
                throw new InvalidOperationException("A spectator spawns nothing: the server makes it a player first (SetSpectator).");
        }

        /// <summary>Remove an object this peer owns. It stops simulating at once; its destruction callbacks and cleanup run at the next safe point.</summary>
        public void Destroy(NetworkObject obj) => _sim.Despawn(obj);

        /// <summary>Recycle a prefab's despawned instances (off by default); call once after starting, before spawning. <paramref name="preloadAmount"/>
        /// instantiates that many up front; <paramref name="hideInactive"/> hides free instances in the hierarchy.</summary>
        public void InitializePool(NetworkObject prefab, int preloadAmount = 0, bool hideInactive = false)
        {
            if (prefab == null)
                throw new ArgumentNullException(nameof(prefab));
            _sim.InitializePool(prefab, preloadAmount, hideInactive);
        }

        /// <summary>Pool the prefab <paramref name="prefab"/> is the root of; see <see cref="InitializePool(NetworkObject, int, bool)"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void InitializePool(GameObject prefab, int preloadAmount = 0, bool hideInactive = false)
            => InitializePool(prefab != null ? prefab.GetComponent<NetworkObject>() : null, preloadAmount, hideInactive);

        /// <summary>Call an object's tick and render callbacks on this peer again; see <see cref="RemoveFromLoop"/>.</summary>
        public void AddToLoop(NetworkObject obj) => _sim.SetInLoop(obj, true);

        /// <summary>Stop an object's NetworkFixedUpdate and NetworkRender on this peer, and components driven by them (NetworkTransform). Start, Destroy,
        /// replication, change callbacks and RPCs go on. Per peer; instances start as the prefab's <see cref="NetworkObject.AddToNetworkLoop"/>.</summary>
        public void RemoveFromLoop(NetworkObject obj) => _sim.SetInLoop(obj, false);

        /// <summary>The spawned object with this identity, if it is on this peer. A <see cref="NetworkObjectRef"/> carries such an identity.</summary>
        public bool TryGetObject(NetId id, out NetworkObject obj) => _sim.FindObject(id, out obj);

        /// <summary>The object <paramref name="reference"/> names, if it is on this peer; null if not.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkObject GetObject(NetworkObjectRef reference) => reference.GetObject(this);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetObject(NetworkObjectRef reference, out NetworkObject obj) => reference.TryGetObject(this, out obj);

        /// <summary>The behaviour <paramref name="reference"/> names, if its object is on this peer; null if not.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T GetBehaviour<T>(NetworkBehaviourRef<T> reference) where T : NetworkBehaviour => reference.GetBehaviour(this);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetBehaviour<T>(NetworkBehaviourRef<T> reference, out T behaviour) where T : NetworkBehaviour => reference.TryGetBehaviour(this, out behaviour);

        /// <summary>The <typeparamref name="T"/> on the object whose <see cref="NetworkObject.Id"/> is <paramref name="id"/>, if that object is on this peer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetBehaviour<T>(int id, out T behaviour) where T : NetworkBehaviour => (behaviour = TryGetObject(id, out NetworkObject obj) ? obj.GetBehaviour<T>() : null) != null;

        /// <summary>First behaviour of type T across objects (a per-sandbox singleton, say); null if none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T FindBehaviour<T>() where T : NetworkBehaviour => _behavioursByType.First<T>();

        /// <summary>Run a behaviour without a NetworkObject on this peer's ticks while enabled: NetworkStart at the tick's end, then NetworkFixedUpdate
        /// per tick and NetworkRender per frame. Sandbox scenes and <see cref="LocalInstantiate(GameObject)"/> attach theirs for you. With
        /// <paramref name="resimulate"/> a predicting client re-runs it for each resimulated tick.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AttachBehaviour(NetickBehaviour behaviour, bool resimulate = false) => _sim.Attach(behaviour, resimulate);

        /// <summary>Stop running a behaviour from <see cref="AttachBehaviour"/>: it runs to the tick's end, then receives NetworkDestroy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DetachBehaviour(NetickBehaviour behaviour) => _sim.Detach(behaviour);

        /// <summary>Uses Unity's active scene and physics scene (<see cref="Network.Primary"/>); others run in their own, with isolated physics.</summary>
        public bool IsPrimary { get; private set; }

        /// <summary>The main scene, home of spawned objects, whose physics is stepped. None while <see cref="IsAwaitingSession"/>.</summary>
        public Scene Scene => _scenes != null ? _scenes.MainScene : default;

        /// <summary>Every scene this sandbox owns, main scene first.</summary>
        public IReadOnlyList<Scene> Scenes => _scenes != null ? _scenes.SceneList : Array.Empty<Scene>();

        /// <summary>Catalog index of the main scene; -1 when it is not loadable by index.</summary>
        public int SceneIndex => _scenes?.Main != null ? _scenes.Main.Index : -1;

        /// <summary>A scene operation is running or queued (including initial loading).</summary>
        public bool IsSceneLoading => _scenes != null && _scenes.IsBusy;

        private SceneSystem SessionScenes => _scenes ?? throw new InvalidOperationException("This sandbox has no session yet: it has its scenes once it connects.");

        /// <summary>[Session host] Replace the main scene. Persistent objects, and those spawned during the switch, move; the rest despawn.</summary>
        public void SwitchScene(int sceneIndex)   => SessionScenes.RequestSwitch(sceneIndex);
        public void SwitchScene(string sceneName) => SwitchScene(FindScene(sceneName));

        /// <summary>[Session host] Load a scene additively. With <see cref="LocalPhysicsMode.None"/> its content shares the main scene's physics.</summary>
        public void LoadSceneAsync(int sceneIndex, LocalPhysicsMode physics = LocalPhysicsMode.None) => SessionScenes.RequestLoad(sceneIndex, physics);
        public void LoadSceneAsync(string sceneName, LocalPhysicsMode physics = LocalPhysicsMode.None) => LoadSceneAsync(FindScene(sceneName), physics);

        /// <summary>[Session host] Unload an additive scene and despawn its scene objects.</summary>
        public void UnloadSceneAsync(Scene scene)      => SessionScenes.RequestUnload(scene, -1);
        /// <summary>[Session host] Unload the most recently loaded additive instance of a scene.</summary>
        public void UnloadSceneAsync(int sceneIndex)   => SessionScenes.RequestUnload(default, sceneIndex);
        public void UnloadSceneAsync(string sceneName) => UnloadSceneAsync(FindScene(sceneName));

        private int FindScene(string name)
        {
            int index = SessionScenes.Handler.FindScene(name);
            if (index < 0)
                throw new ArgumentException($"No scene named '{name}' in the scene catalog.", nameof(name));
            return index;
        }

        /// <summary>Host-client, set at start: the server relays all input to every client, so <see cref="NetworkBehaviour.FetchInput{T}(out T, int)"/>
        /// there also returns other players' input. Off, input goes from a client to its server only.</summary>
        public bool ForwardInput { get; private set; }

        /// <summary>Host-client: milliseconds from sampling input to its tick on this peer; it is sent at once, and receivers hold it that long.
        /// May change while running; <see cref="InputDelayTicks"/> is what applies.</summary>
        public int InputDelayMilliseconds { get => _inputDelayMs; set => _inputDelayMs = Math.Max(0, value); }

        /// <summary><see cref="InputDelayMilliseconds"/> in ticks, capped by the input history beside the prediction budget; 0 outside host-client.</summary>
        public int InputDelayTicks => InputTravels ? Math.Min(Mathf.RoundToInt(_inputDelayMs * TickRate / 1000f), _sim.MaxInputDelayTicks) : 0;

        /// <summary>Players this peer sends input for (split screen), set at start.</summary>
        public int LocalPlayers => _sim.LocalPlayers;

        /// <summary>Stage this peer's input from OnInput or NetworkUpdate. Every tick of the frame takes it and it clears after the last; a frame
        /// without ticks keeps it, so add presses via <see cref="GetInput{T}"/>. Each INetworkInput type is its own stream.</summary>
        public void SetInput<T>(in T input, int player = 0) where T : unmanaged, INetworkInput
        {
            if (player < 0 || player >= LocalPlayers)
                throw new ArgumentOutOfRangeException(nameof(player), $"Local player {player} is outside 0..{LocalPlayers - 1}.");
            if (!IsRunning || IsAwaitingSession || _awaitingPeerId || IsSpectator)
                return;
            _sim.SetLocalInput(in input, player);
        }

        /// <summary>The input staged for the next tick; default until some is.</summary>
        public T GetInput<T>(int player = 0) where T : unmanaged, INetworkInput => _sim.GetLocalInput<T>(player);

        /// <summary>A peer's input of type T for the simulated tick, without an object; found where FetchInput finds it.</summary>
        public bool FetchInputFor<T>(NetworkPlayerId peer, out T input, out bool isDuplicated, int player = 0) where T : unmanaged, INetworkInput
        {
            if (peer.IsValid)
                return _sim.TryFetchInputFor(peer.Native, player, out input, out isDuplicated);
            (input, isDuplicated) = (default, false);
            return false;
        }

        /// <summary>The moment <paramref name="player"/> looked at as it sampled the simulated tick's input, while lag compensation is on. A server
        /// keeps it within <see cref="MaxRewindTicks"/> before this tick and never earlier than the last it gave; a client knows only its own.
        /// False until one arrives.</summary>
        public bool TryGetRewindContext(NetworkPlayerId player, out RewindContext context)
        {
            if (player.IsValid)
                return _sim.TryGetRewindContext(player.Native, out context);
            context = default;
            return false;
        }

        /// <summary>The ticks a server rewinds at most for lag compensation: <see cref="NetickConfig.MaxRewindTime"/> at the tick rate.</summary>
        public int MaxRewindTicks { get; private set; }

        internal bool  LagCompensation;
        internal float AlphaPrecision;

        /// <summary>A predicting client, ahead now or not (<see cref="IsPredicting"/>). False on a server or host, also once a client becomes host.</summary>
        public bool HasPrediction => _sim.HasPrediction;

        /// <summary>True while a predicting client runs ahead of server state it can still correct to. False once the newest server state is
        /// <see cref="NetickConfig.MaxPredictedTicks"/> behind, a second by default, as when the server stalls or the host is lost: the
        /// simulation runs on from what it shows, and the next server state corrects it as any misprediction.</summary>
        public bool IsPredicting => _sim.IsPredicting;

        /// <summary>A predicting client re-running a tick on newer server state. Effects belong to a tick's first run; RPCs are not sent.</summary>
        public bool IsResimulating => _sim.IsResimulating;

        /// <summary>The ticks the last rollback's resimulation re-ran; 0 on a peer that does not predict.</summary>
        public int ResimulationCount => _sim.ResimulationCount;

        /// <summary>Inside a resimulated NetworkFixedUpdate: which of those ticks it is, from 0.</summary>
        public int ResimulationStep => _sim.ResimulationStep;

        /// <summary>Objects re-run each reconcile (input-owned proxies); 0 on a server or host. Others it touches are predicted but do not re-run.</summary>
        public int ResimulatedObjectCount => _sim.ResimulatedObjectCount;

        public PhysicsType PhysicsType { get; private set; }
        internal bool PhysicsRetained;
        /// <summary>Use for 3D queries in this sandbox instead of <see cref="UnityEngine.Physics"/>.</summary>
        public PhysicsScene   Physics   => _scenes != null ? _scenes.Physics : default;
        /// <summary>Use for 2D queries in this sandbox instead of <see cref="UnityEngine.Physics2D"/>.</summary>
        public PhysicsScene2D Physics2D => _scenes != null ? _scenes.Physics2D : default;

        /// <summary>A predicting client steps physics per resimulated tick, so predicted bodies run ahead and are corrected; off, they follow state.</summary>
        public bool PhysicsPrediction { get; set; }

        /// <summary>Interpolate non-networked rigidbodies between physics steps, which run at the tick rate.</summary>
        public bool InterpolateLocalRigidbodies { get; set; } = true;

        /// <summary>A predicting client restoring server state before resimulating; NetcodeIntoGameEngine runs for changed or drawn-away objects.</summary>
        public bool IsRollback { get; internal set; }

        private LocalRigidbodies _localBodies;

        internal LocalRigidbodies LocalBodies
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _localBodies ??= new LocalRigidbodies(this);
        }

        /// <summary>A non-networked rigidbody that prediction leaves alone and draws smoothly; found for you in its scenes and LocalInstantiate.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AttachRigidbody(Rigidbody body) => LocalBodies.Attach(body);

        /// <inheritdoc cref="AttachRigidbody(Rigidbody)"/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AttachRigidbody(Rigidbody2D body) => LocalBodies.Attach(body);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DetachRigidbody(Rigidbody body) => LocalBodies.Detach(body);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DetachRigidbody(Rigidbody2D body) => LocalBodies.Detach(body);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SyncPhysicsTransforms()
        {
            if (PhysicsType == PhysicsType.Physics2D)
                UnityEngine.Physics2D.SyncTransforms();
            else
                UnityEngine.Physics.SyncTransforms();
        }

        private void AttachPhysicsStep()
        {
            // From the first tick; it skips the steps PhysicsPrediction leaves out.
            if (TryGetComponent(out PhysicsSimulationStep step) || PhysicsType != PhysicsType.None)
                _sim.AttachNow(step != null ? step : gameObject.AddComponent<PhysicsSimulationStep>(), resimulate: true);
        }

        /// <summary>Interest management: which objects sync to each peer, by custom interest group, by area of interest
        /// (<see cref="NetickConfig.EnableAreaOfInterest"/>), and per peer (<see cref="NetickConfig.PerPeerRates"/>).</summary>
        public InterestManagement InterestManagement { get; private set; }

        /// <summary>Interpolate objects this peer authors or predicts: smooth, but a tick behind. Off gives a predicted avatar zero input lag,
        /// stepping at the tick rate. Proxies always interpolate.</summary>
        public bool InterpolateLocal { get => _sim.InterpolateLocal; set => _sim.InterpolateLocal = value; }

        /// <summary>A server or peer syncs changes every this many ticks: less bandwidth, more latency. Clients send their input every tick.</summary>
        public int SyncDivisor { get => _syncDivisor; set => _syncDivisor = Math.Max(1, value); }

        internal bool DividesSync => _syncDivisor > 1 && (IsServer || StartMode == NetworkStartMode.Peer);

        private int _syncDivisor = 1;

        /// <summary>Where NetworkRender runs: Netick's Update, before game Updates, or its LateUpdate (default), before the game's LateUpdates.</summary>
        public NetworkRenderInvokeOrder RenderInvokeOrder { get; set; } = NetworkRenderInvokeOrder.LateUpdate;

        /// <summary>Run NetworkRender and interpolation in a batch-mode build (off by default). Change callbacks run either way.</summary>
        public bool InvokeRenderInHeadless { get; set; }

        internal bool InvokesRender { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => InvokeRenderInHeadless || !Network.IsHeadless; }

        /// <summary>Call NetworkDestroy on every object at shutdown. Off, they go without it; a client leaving its session still gets it.</summary>
        public bool InvokeDestroyOnShutdown { get; set; }

        /// <summary>Call NetworkUpdate each frame. Turn it off to save the calls when no behaviour needs them.</summary>
        public bool InvokeUpdate { get; set; } = true;

        internal bool IsClientNotReady
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !IsServer && StartMode == NetworkStartMode.Client && (!IsConnected || _serverDue || _scenes == null || _scenes.DeferProxies || _scenes.SceneOwnerLoading);
        }

        internal bool IsLoadingMainScene { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _scenes != null && (!_scenes.Ready || _scenes.Switching); }

        /// <summary>Behaviours and listeners on inactive children are networked (<see cref="NetickConfig.IncludeInactiveObjects"/>).</summary>
        public bool IncludeInactiveObjects { get; private set; }

        /// <summary>True only during NetworkRender, when [Smooth] properties report interpolated values instead of simulation state.</summary>
        public bool IsRendering => _sim.IsRendering;

        /// <summary>Records what this sandbox holds, for replays. Any peer can record.</summary>
        public Recorder Recorder { get; private set; }

        /// <summary>In a replay sandbox, controls what it plays: pause, speed, seek.</summary>
        public Replay Replay { get; private set; }

        /// <summary>Started by <see cref="Network.StartAsReplay"/>: this sandbox only plays recorded frames.</summary>
        public bool IsReplaySandbox => StartMode == NetworkStartMode.Replay;

        /// <summary>Replication memory and live entity and connection counts. Walks every record, so not for every frame.</summary>
        public NetickMemoryInfo MemoryInfo() => HasWorld ? World.MemoryInfo() : default;

        /// <summary>Bytes of networked state this peer holds: <see cref="GetWorldStateBlockCount"/> blocks of <see cref="GetWorldStateBlockSize"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long GetWorldStateTotalSize() => World.StateBlockCount(out long bytes) * bytes;

        /// <summary>The byte size of each block of networked state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long GetWorldStateBlockSize()
        {
            World.StateBlockCount(out long bytes);
            return bytes;
        }

        /// <summary>How many blocks this peer's networked state is held in. More are added as objects need room.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetWorldStateBlockCount() => World.StateBlockCount(out _);

        /// <summary>Copies block <paramref name="blockIndex"/> of this peer's networked state, <see cref="GetWorldStateBlockSize"/> bytes, to
        /// <paramref name="target"/>. The layout is internal and differs between peers: compare a copy only with this peer's own.
        /// <c>GetStateRef()</c> on an object or behaviour finds its state in a copy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void CopyWorldStateTo(int blockIndex, byte* target) => CopyWorldStateTo(blockIndex, target, GetWorldStateBlockSize());

        /// <inheritdoc cref="CopyWorldStateTo(int, byte*)"/>
        public unsafe void CopyWorldStateTo(int blockIndex, Span<byte> target)
        {
            fixed (byte* p = target)
                CopyWorldStateTo(blockIndex, p, target.Length);
        }

        /// <inheritdoc cref="CopyWorldStateTo(int, byte*)"/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void CopyWorldStateTo(int blockIndex, byte[] target) => CopyWorldStateTo(blockIndex, new Span<byte>(target));

        private unsafe void CopyWorldStateTo(int blockIndex, byte* target, long capacity)
        {
            long bytes = World.CopyStateBlock(blockIndex, target, capacity);
            if (bytes < 0)
                throw new ArgumentOutOfRangeException(nameof(blockIndex), blockIndex, "Past the last world state block.");
            if (bytes > capacity)
                throw new ArgumentException($"The target holds {capacity} bytes; a world state block is {bytes}.", nameof(target));
        }

        /// <summary>Differs when two prefab lists disagree on the wire: length, then each prefab's behaviour types, layouts, parents and spawn
        /// pose. Names don't count, so a server may strip prefabs. <paramref name="includeInactive"/>: as in <see cref="NetickConfig.IncludeInactiveObjects"/>.</summary>
        public static ulong PrefabFingerprint(IReadOnlyList<NetworkObject> prefabs, bool includeInactive = false)
        {
            ulong h = Fnv1a.Basis64;
            void Add(ulong v) => h = Fnv1a.Hash64(v, h);
            int count = prefabs?.Count ?? 0;
            Add((ulong)count);
            for (int p = 0; p < count; p++)
            {
                if (prefabs[p] == null)
                {
                    Add(0);
                    continue;
                }

                prefabs[p].GetComponentsInChildren(true, _fingerprintScratch);
                for (int i = _fingerprintScratch.Count - 1; i >= 0 && !includeInactive; i--)
                {
                    Transform b = _fingerprintScratch[i].transform;
                    if (InactiveBelow(b, b.GetComponentInParent<NetworkObject>(true).transform))
                        _fingerprintScratch.RemoveAt(i);
                }

                Add((ulong)_fingerprintScratch.Count + 1);
                Add(prefabs[p].SyncSpawnPose ? 1UL : 0UL);
                Add((ulong)prefabs[p].GatherNested().Length);
                foreach (NetworkBehaviour b in _fingerprintScratch)
                {
                    h = Fnv1a.Hash64(b.GetType().FullName, h);
                    Add((ulong)b.StateSizeBytes);
                    Add((ulong)b.InputOwnerOnlySizeBytes);
                    Add((ulong)b.StateOwnerOnlySizeBytes);
                    Add((ulong)b.LayoutVariant);
                    Add(b.SchemaHash);
                    if (b is NetworkParentable parentable)
                        Add(parentable.WantsParent ? 1UL : 2UL);
                }
            }

            _fingerprintScratch.Clear();
            return h;
        }

        private static readonly List<NetworkBehaviour> _fingerprintScratch = new();

        private static ulong VersionFingerprint(string version) => Fnv1a.Hash64(version);

        private ulong ProtocolFingerprint { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => PrefabsFingerprint ^ VersionFingerprint(GameVersion) ^ CodeGenRegistry.SchemaHash; }

        internal void Init(SandboxLaunchData d, bool primary)
        {
            _launch = d;
            if (_own == null)   // made as it first starts; a later session keeps it
                _own = NetickConfig.CopyOf(d.Config != null ? d.Config : NetickConfig.Default);
            NetickConfig c = _own;
            StartMode         = d.Mode;
            IsPrimary         = primary;
            IsServer          = d.Mode != NetworkStartMode.Client && d.Mode != NetworkStartMode.Peer && !IsReplaySandbox;
            PhysicsType       = c.PhysicsType;
            PhysicsPrediction = c.PhysicsPrediction;
            if (!_resuming)   // a later session keeps what the game set since, its subscriptions and its identity
            {
                ReconnectAttempts     = c.ReconnectAttempts;
                ReconnectDelaySeconds = c.ReconnectDelaySeconds;
                SetConnectionData(d.ConnectionData);
                Events   = new NetworkCallbacks(this);
                Identity = IdentityFor(d);   // a member back with its identity gets its old peer id
            }

            InterpolateLocalRigidbodies = c.InterpolateLocalRigidbodies;
            RenderInvokeOrder           = c.RenderInvokeOrder;
            InvokeRenderInHeadless      = c.InvokeRenderInHeadless;
            InvokeDestroyOnShutdown     = c.InvokeDestroyOnShutdown;
            InvokeUpdate                = c.InvokeUpdate;
            IncludeInactiveObjects      = c.IncludeInactiveObjects;
            InputDelayMilliseconds      = c.InputDelayMilliseconds;
            // Prefab ids are list positions, so peers must agree on the list, as on the game's version, or spawn the wrong things.
            GameVersion        = c.VersionOrApplication;
            PrefabsFingerprint = PrefabFingerprint(LaunchPrefabs, c.IncludeInactiveObjects);
            MakeSimulation();
            Recorder = new Recorder(this);
            Replay   = new Replay(this);
            // The sandbox prefab's behaviours know their sandbox from the start, even on a client still connecting.
            foreach (NetickBehaviour b in GetComponentsInChildren<NetickBehaviour>(true))
                b.Sandbox = this;
            try
            {
                IsAwaitingSession = TakesSessionSettings(d) || WaitsForRoom(d) || _outOfRoom;
                if (IsAwaitingSession)
                    StartShell();
                else if (TryRoomSession(d, out NetickConfig session, out int[] strides, out byte[] core))
                    BeginSession(session, strides, core, 0, OwnsRoom(PeerRoom(d), d));
                else
                    BeginSession(null, null, default, 0, SessionHostOf(d));
                if (!IsAwaitingSession)
                    ConnectSession();
                StartTransport(d);
                JoinRoom();
            }
            catch
            {
                IsRunning = false;
                Attempt(static sb =>
                {
                    sb.LocalBodies.Clear();
                    if (sb.HasWorld)
                        sb._sim.TeardownObjects();
                });
                Attempt(static sb => sb._transport?.Stop());
                Attempt(static sb =>
                {
                    sb.Recorder?.Release();
                    sb.Replay?.Close();
                    sb._sim?.ReleaseInputs();
                    sb.World.Dispose();
                    sb.World = default;
                    sb._hidden.ShowAll();
                    sb._scenes?.Shutdown();
                    sb._scenes = null;
                    if (!sb._resuming)
                    {
                        sb._kickData.Free();
                        sb._conns.Free();
                        sb._refusalData.Free();
                        sb.ReleaseTransfers();
                        sb.Events?.Clear();
                    }
                });
                throw;
            }
        }

        private static bool TakesSessionSettings(SandboxLaunchData d) => d.Mode == NetworkStartMode.Client;

        /// <summary>The prefab list it started with: the launch's, else its config's.</summary>
        private IReadOnlyList<NetworkObject> LaunchPrefabs => _launch.Prefabs ?? _own.Prefabs;

        private void MakeSimulation()
        {
            Simulation old = _sim;
            _sim              = new Simulation(this, LaunchPrefabs, _own.Predict && StartMode == NetworkStartMode.Client);
            _sim.LocalPlayers = Math.Max(1, _own.LocalPlayers);
            if (_resuming && old != null)
                _sim.TakeOver(old);
            _sim.OnSpawned   += Events.ObjectCreated;
            _sim.OnDespawned += Events.ObjectDestroyed;
        }

        private void StartShell()
        {
            UseSettings(_own);
            NetickConfigData cfg = _own.CoreConfig(StartMode, _launch.LocalPeer);
            cfg.ApplicationProtocol ^= ProtocolFingerprint;
            TakeSettings(in cfg, !_launch.LocalPeer.IsValid && cfg.LocalPeer == 0 && StartMode == NetworkStartMode.Client, joined: false);
        }

        /// <summary>Run with <paramref name="settings"/>: its own copy, or the session's settings it joined with.</summary>
        private void UseSettings(NetickConfig settings)
        {
            if (_settings != null && _settings != _own && _settings != settings)
                DestroySettings(_settings);
            _settings = settings;
        }

        private void TakeSettings(in NetickConfigData cfg, bool awaitsPeerId, bool joined)
        {
            NetickConfig c = _settings;
            _hostMigration = c.HostMigration;
            if (c.HostMigration)
                (MigrationSnapshotSeconds, MigrationReconnectSeconds, MigrationWaitSeconds) = (c.MigrationSnapshotSeconds, c.MigrationReconnectSeconds, c.MigrationWaitSeconds);
            SyncDivisor     = c.SyncDivisor;
            ForwardInput    = c.ForwardInput && StartMode is NetworkStartMode.Host or NetworkStartMode.Server or NetworkStartMode.Client;
            CoreConfig      = cfg;
            TickRate        = cfg.TickRate > 0 ? cfg.TickRate : 60f;
            if (PhysicsRetained)
                Network.ApplyPhysicsTimestep(PhysicsType, TickRate);
            LagCompensation = c.EnableLagCompensation && StartMode is NetworkStartMode.Host or NetworkStartMode.Server or NetworkStartMode.Client;
            AlphaPrecision  = c.LagCompensationAlphaPrecision;
            MaxRewindTicks  = Math.Max(1, (int)Math.Ceiling(c.MaxRewindTime * TickRate - 1e-3f));
            Mode            = DeriveMode(StartMode, in cfg);
            _awaitingPeerId = awaitsPeerId;
            string name  = _launch.Name;
            bool   first = _name == null;   // a peer can join its room's session as it starts
            if (!joined || first)
                _derivedName = string.IsNullOrEmpty(name);
            if (_derivedName || !joined || first)
                _name = !_derivedName ? name : _awaitingPeerId ? Mode : $"{Mode} (peer {LocalPeer})";   // before anything logs
            EnableLogging      = c.EnableLogging;
            InterestManagement = new InterestManagement(this, c, cfg.MaxPeers);
            Monitor            = new NetworkMonitor(this, Mathf.Max(1, Mathf.RoundToInt(TickRate)), c.EnableProfiling);
            foreach (var l in GetComponentsInChildren<NetworkEventsListener>(true))
                Events.Subscribe(l);
            gameObject.name = $"Netick Sandbox — {Name}";
            IsRunning       = true;
        }

        /// <summary>Begin a session: with <paramref name="joined"/>, the settings, input strides and core settings of a session this member joins; null
        /// begins one of its own.</summary>
        private void BeginSession(NetickConfig joined, int[] strides, ReadOnlySpan<byte> session, uint assignedPeer, bool sessionHost, uint assignedEpoch = 0)
        {
            bool wasAwaiting = IsAwaitingSession;
            try
            {
                UseSettings(joined ?? _own);
                NetickConfig      c    = _settings;
                SandboxLaunchData d    = _launch;
                NetickConfigData  cfg  = c.CoreConfig(d.Mode, d.LocalPeer);
                bool              join = !session.IsEmpty;
                if (join && !NetickWorld.ReadSessionConfig(ref cfg, session))
                    throw new InvalidOperationException("This sandbox cannot hold its session's settings.");
                if (join)
                {
                    c.TakeCore(in cfg);
                    cfg.MaxConnections = c.CoreMaxConnections(d.Mode);
                }

                _inputStrides = join ? strides : d.Mode != NetworkStartMode.Replay ? EntityTypes.InputStrides(Math.Max(1, c.LocalPlayers)) : null;
                _sessionHost  = sessionHost;
                if (assignedPeer != 0)
                    cfg.LocalPeer = assignedPeer;
                if (d.ReliableBufferBytes > 0)
                    cfg.ReliableBufferBytes = d.ReliableBufferBytes;
                // Each later session is a new occupancy of its peer id, minting above the last, so peers see a successor, not a zombie.
                // It wraps within the core's range: only a peer that saw this one 2047 sessions ago could mistake it.
                if (_occupancy > 0)
                    cfg.LocalEpoch = 1 + (cfg.LocalEpoch + _occupancy - 1) % LaterOccupancies;
                if (assignedEpoch > 0 && assignedEpoch <= LaterOccupancies && assignedEpoch > cfg.LocalEpoch)
                    cfg.LocalEpoch = assignedEpoch;
                if (d.Mode == NetworkStartMode.Replay)
                    FitRecording(ref cfg, d.ReplayReader != null ? d.ReplayReader.Info : d.ReplayClip.Info);
                if (d.Mode == NetworkStartMode.Client && c.Predict)
                    cfg.RetainRemoteState = true;
                // Interest groups (the last for input) and per-peer rates shape the wire, so all peers derive them alike; joins and recordings carry them.
                if (d.Mode != NetworkStartMode.Replay && !join)
                    (cfg.MaxGroups, cfg.SyncDivisors) = (c.MakeInterestGrid().GroupsNeeded + 1, cfg.SyncDivisors | c.UsesPerPeerRates);
                cfg.ApplicationProtocol ^= ProtocolFingerprint;
                bool awaitsPeerId = !d.LocalPeer.IsValid && cfg.LocalPeer == 0 && (d.Mode == NetworkStartMode.Client || (d.Mode == NetworkStartMode.Peer && !sessionHost));
                if (c.EnableMultithreading && cfg.Jobs.Dispatch == IntPtr.Zero)
                    cfg.Jobs = NativeJobs.System;
                // This member's own limits are times: in ticks, they follow the session's tick rate.
                float rate = cfg.TickRate > 0 ? cfg.TickRate : 60f;
                cfg.ClockMaxStepsPerFrame = Math.Max(1, (int)(c.MaxAllowedTimestep * rate + 1e-3f));
                _sim.TakeSessionRate(rate, c.MaxPredictedTicks);
                TakeSettings(in cfg, awaitsPeerId, join);
                World             = new NetickWorld(in cfg);
                IsAwaitingSession = false;
                InitSession(in cfg);
                _hadSession = true;
            }
            catch
            {
                IsAwaitingSession = wasAwaiting;
                if (wasAwaiting)
                    Attempt(static sb =>
                    {
                        sb._scenes?.Shutdown();
                        sb._scenes = null;
                        sb.Rpc     = null;
                        if (sb.HasWorld)
                        {
                            sb.World.Dispose();
                            sb.World = default;
                        }
                    });
                throw;
            }
        }

        private void InitSession(in NetickConfigData cfg)
        {
            NetickConfig      c = _settings;
            SandboxLaunchData d = _launch;
            RegisterTypes(in cfg);
            Rpc = new RpcDispatcher(this, in cfg);
            _sim.PrepareSandboxObject(gameObject);
            var handler = GetComponent<NetworkSceneHandler>();
            if (handler == null)
                handler = gameObject.AddComponent<DefaultSceneHandler>();
            handler.Sandbox = this;
            _scenes         = new SceneSystem(this, handler, IsServer || _sessionHost, c.MaxAdditiveScenes, d.StartScene);
            _scenes.Begin(reload: _hadSession);
            BeginMembership();
            if (d.Mode == NetworkStartMode.Replay)
            {
                _sim.Playback = true;
                if (d.ReplayReader != null)
                    Replay.BeginPlayback(d.ReplayReader);
                else
                    Replay.BeginPlayback(d.ReplayClip);
            }

            Recorder.CompressFile     = c.ReplayFileCompression;
            Recorder.KeyframeInterval = c.ReplayKeyframeInterval;
            _recordOnStart            = c.ReplayRecordOnStartup && d.Mode != NetworkStartMode.Replay;
            RecordOnStart();
        }

        private void StartTransport(SandboxLaunchData d)
        {
            _given = d.Transport;
            if (_given != null && (_simulated == null || _simulated.Inner != _given))
            {
                _conditionsFromEditorDefault = d.NetworkConditions == null && Application.isEditor && d.Mode == NetworkStartMode.Client && !Network.EditorStartConditionsForServers;
                _simulated                   = new SimulatedTransport(_given) { Conditions = Network.StartConditionsFor(d)?.Clone() };
            }

            _transport = _given != null ? _simulated : null;
            _transport?.Start(this, IsServer, d.Port);
            LogLifecycle(_resuming ? "Left the session: ready to connect again." : d.Port > 0 ? $"Started on port {d.Port}." : "Started.");
        }

        private bool  _hadSession, _sessionHost, _hostMigration;   // the session's Host Migration, as it began
        private int[] _inputStrides;   // the session host's input types and their strides, in pairs

        /// <summary>A client not yet connected, or one that left: no world runs until its server's settings arrive.</summary>
        public bool IsAwaitingSession { get; private set; }

        private bool _recordOnStart;

        internal void RecordOnStart()
        {
            if (!_recordOnStart || _awaitingPeerId)
                return;
            _recordOnStart = false;
            Attempt(static sb => sb.Recorder.Start(file: Network.NewReplayPath()));
        }

        private void RegisterTypes(in NetickConfigData cfg)
        {
            if (IsServer && !cfg.AcceptRemoteEntities)
                AllowInputs();
            if (IsServer)
                EnableServerRelays(includePools: false);

            // Per prefab, while placed scene objects, the scene state and the member table belong to the session and return to the host.
            foreach (NetworkObjectPool pool in _sim.Pools)
                RegisterLeave(pool);
            World.RegisterLeavePolicy(EntityTypes.SceneObject, NetickStateOwnerLeave.TransferToHost, NetickInputOwnerLeave.Keep);
            World.RegisterLeavePolicy(EntityTypes.SandboxObject, NetickStateOwnerLeave.TransferToHost, NetickInputOwnerLeave.Keep);
            World.RegisterLeavePolicy(EntityTypes.SceneState, NetickStateOwnerLeave.TransferToHost, NetickInputOwnerLeave.Keep);
            World.RegisterLeavePolicy(EntityTypes.Membership, NetickStateOwnerLeave.TransferToHost, NetickInputOwnerLeave.Keep);
            World.RegisterLeavePolicy(EntityTypes.Presence, NetickStateOwnerLeave.Destroy, NetickInputOwnerLeave.Keep);
            // Scene objects share a type, so each answers requests as its own setting says; the session's own entities never change hands.
            World.SetStateOwnershipRequests(EntityTypes.SceneObject, NetickStateOwnershipRequests.Explicit);
            World.SetStateOwnershipRequests(EntityTypes.SandboxObject, NetickStateOwnershipRequests.Explicit);
            World.SetStateOwnershipRequests(EntityTypes.SceneState, NetickStateOwnershipRequests.Refuse);
            World.SetStateOwnershipRequests(EntityTypes.Membership, NetickStateOwnershipRequests.Refuse);
            World.SetStateOwnershipRequests(EntityTypes.Presence, NetickStateOwnershipRequests.Refuse);
            foreach (int type in EntityTypes.AllInputs)
                World.SetStateOwnershipRequests(type, NetickStateOwnershipRequests.Refuse);
            // Members register the session host's input strides, so builds with other input types or player counts still match.
            int[] strides = _inputStrides;
            for (int i = 0; strides != null && i + 1 < strides.Length; i += 2)
                World.RegisterStateStride(strides[i], strides[i + 1]);
        }

        // A server relays forwarded inputs and client-owned objects so other clients see them.
        private void EnableServerRelays(bool includePools)
        {
            if (ForwardInput)
                foreach (int type in EntityTypes.AllInputs)
                    World.RelayType(type, true);
            World.RelayType(EntityTypes.SceneObject, true);
            World.RelayType(EntityTypes.SandboxObject, true);
            if (!includePools)
                return;
            foreach (NetworkObjectPool pool in _sim.Pools)
            {
                NetworkObject prefab = pool.Prefab;
                if (!prefab || RequestPolicy(prefab.StateOwnershipRequests) == NetickStateOwnershipRequests.Refuse)
                    continue;
                World.RelayType(pool.Type, true);
                int nested = prefab.GatherNested().Length;
                for (int k = 0; k < nested; k++)
                    World.RelayType(EntityTypes.Nested(pool.Type, k), true);
            }
        }

        // An authoritative host refuses client entities, so input rings, one per player, are allowed through.
        private void AllowInputs()
        {
            foreach (int type in EntityTypes.AllInputs)
                World.AllowRemoteType(type, maxStateBytes: 4096 * 4, maxPerPeer: 4);
        }

        internal void RegisterLeave(NetworkObjectPool pool)
        {
            NetworkObject prefab = pool.Prefab;
            if (!prefab)
                return;
            RegisterPolicies(pool.Type, prefab);
            int nested = prefab.GatherNested().Length;
            if (nested > EntityTypes.MaxNested)
                throw new InvalidOperationException($"'{prefab.name}' holds {nested} nested NetworkObjects; a prefab may hold {EntityTypes.MaxNested}.");
            for (int k = 0; k < nested; k++)
                RegisterPolicies(EntityTypes.Nested(pool.Type, k), prefab);
        }

        private void RegisterPolicies(int type, NetworkObject prefab)
        {
            NetickStateOwnershipRequests requests = RequestPolicy(prefab.StateOwnershipRequests);
            World.RegisterLeavePolicy(type, prefab.StateOwnerLeave, prefab.InputOwnerLeave);
            World.SetStateOwnershipRequests(type, requests);
            World.RelayType(type, IsServer && requests != NetickStateOwnershipRequests.Refuse);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NetickStateOwnershipRequests RequestPolicy(StateOwnershipRequestPolicy policy) => policy switch
        {
            StateOwnershipRequestPolicy.Grant => NetickStateOwnershipRequests.Grant,
            StateOwnershipRequestPolicy.Refuse => NetickStateOwnershipRequests.Refuse,
            StateOwnershipRequestPolicy.Explicit => NetickStateOwnershipRequests.Explicit,
            _ => StartMode == NetworkStartMode.Peer ? NetickStateOwnershipRequests.Grant : NetickStateOwnershipRequests.Refuse,
        };

        private static void FitRecording(ref NetickConfigData cfg, in ReplayInfo clip)
        {
            if (clip.MaxEntities > 0)
                cfg.MaxEntities = clip.MaxEntities;
            if (clip.MaxGroups > 0)
                cfg.MaxGroups = clip.MaxGroups;
            if (clip.StateBlockBytes > 0)
                cfg.StateBlockBytes = (UIntPtr)clip.StateBlockBytes;
            if (clip.MaxPeers > 0)
                cfg.MaxPeers = clip.MaxPeers;
            cfg.LocalPeer            = (uint)cfg.MaxPeers;
            cfg.MaxPeers             += 1;
            cfg.TickRate             = Mathf.Max(1, Mathf.RoundToInt(clip.TickRate));
            cfg.AcceptRemoteEntities = true;
            cfg.Relay                = false;
        }

        private static string DeriveMode(NetworkStartMode mode, in NetickConfigData cfg) => mode switch
        {
            NetworkStartMode.SinglePlayer => "Single Player",
            NetworkStartMode.Server => cfg.AcceptRemoteEntities ? "Server (non-authoritative)" : "Server (authoritative)",
            NetworkStartMode.Host => cfg.AcceptRemoteEntities ? "Host (non-authoritative)" : "Host (authoritative)",
            NetworkStartMode.Client => "Client",
            NetworkStartMode.Replay => "Replay",
            _ => "P2P Peer",
        };

        internal void FrameUpdate(float deltaTime, bool render = true)
        {
            if (!IsRunning || _inFrame)
                return;
            _inFrame = true;
            try
            {
                _frameTime += deltaTime;   // the frame's arrival clock advances before any transport poll
                if (IsAwaitingSession)
                {
                    PollForSession();
                    _sim.ApplyAttachment();
                }
                else
                {
                    _scenes.Update();
                    if (_awaitingPeerId)
                    {
                        PollInbound();
                        _sim.ApplyAttachment();
                    }
                    else
                    {
                        Monitor.BeginFrame();
                        long began = System.Diagnostics.Stopwatch.GetTimestamp();
                        _sim.Simulate(deltaTime);
                        if (IsSessionHost)
                            _session.SendMigrationSnapshot(World, ref _conns, _frameTime, Rpc.ReliableLimit);
                        else if (StartMode == NetworkStartMode.Client)
                            FollowHostTimeline();
                        SampleMonitor(began);
                        if (render && !_shutdownRequested)
                            _sim.Render(deltaTime);
                    }
                }
            }
            finally
            {
                _inFrame = false;
            }

            if (_shutdownRequested)
                Shutdown();
            else if (IsLeaving && (_conns.Count == 0 || _frameTime >= _leaveBy))
                SessionEnded();
            else if (_resetRequested)
                ResetSession();
            else if (RetryDue())
                Redial();
        }

        internal void RenderFrame(float deltaTime)
        {
            if (!IsRunning || _inFrame || IsAwaitingSession || _awaitingPeerId)
                return;
            _inFrame = true;
            try
            {
                _sim.Render(deltaTime);
            }
            finally
            {
                _inFrame = false;
            }

            if (_shutdownRequested)
                Shutdown();
            else if (_resetRequested)
                ResetSession();
        }

        internal void NotifyStarted()
        {
            IsStarted = true;
            if (_scenes.IsSceneOwner && !IsReplaySandbox)
                _sim.RegisterSandboxObject();
            AttachPhysicsStep();
            Network.RaiseSandboxStarted(this);
            AttachBehavioursOf(gameObject);
            if (_startedOnce)
                return;
            _startedOnce = true;
            Events.Startup();
        }

        internal void RaiseInterestChanged(NetworkObject no, bool interested)
        {
            NetworkObject.CallEach(no.NetworkedBehaviours, static (b, on) => b.OnInterestChanged(on), interested);
            Events.InterestChanged(no, interested);
        }

        private void OnDestroy()
        {
            _destroyed = true;
            if (IsRunning)
            {
                _inFrame = false;
                Shutdown();
            }

            if (_settings != _own)
                DestroySettings(_settings);
            DestroySettings(_own);
            (_settings, _own) = (null, null);
        }

        private Simulation                                _sim;
        private readonly Dictionary<Type, BehaviourHooks> _behaviourHooks  = new();
        private bool                                      _inFrame, _shutdownRequested, _destroyed;
        private SandboxLaunchData                         _launch;
        private bool                                      _resetRequested, _resuming, _startedOnce;
        private uint                                      _occupancy;
        private const uint                                LaterOccupancies = 2047;
        private int                                       _inputDelayMs;

        internal Simulation       Sim        => _sim;
        internal NetickConfigData CoreConfig { get => _config; private set => (_config, _idStride) = (value, (uint)value.MaxEntities + 1); }

        private NetickConfigData _config;
        private int MaxPeerIds => _config.MaxPeers;   // peer ids this world can hold (0 = the core's default)
        private uint _idStride;   // NetworkObject.Id = birth peer * this + local index

        /// <summary>The game's version this sandbox started with: peers of another version are refused, and so are recordings made by one.</summary>
        public string GameVersion { get; private set; }

        /// <summary>The settings this sandbox runs with, a copy of its own: those of the config it started from, and a client's are its
        /// server's once it joins. It reads them as a session begins: change a running sandbox through its own properties.</summary>
        public NetickConfig Config { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _settings; }

        private NetickConfig _own, _settings;   // its copy of the config it started from; the settings of its session

        private static void DestroySettings(NetickConfig settings)
        {
            if (settings != null && Application.isPlaying)
                Destroy(settings);
            else if (settings != null)
                DestroyImmediate(settings);
        }

        internal ulong         PrefabsFingerprint { get; private set; }
        internal RpcDispatcher Rpc                { get; private set; }

        private SceneSystem _scenes;

        internal SceneSystem SceneSystem => _scenes;

        internal bool OwnsScene(Scene scene)          => _scenes != null && _scenes.OwnsScene(scene);
        internal void OnUnitySceneLoaded(Scene scene) => _scenes?.OnUnitySceneLoaded(scene);

        /// <summary>The interest group input lives in: the last one, which a connection is interested in only where input is to travel.</summary>
        internal int InputGroup => CoreConfig.MaxGroups - 1;

        private bool InputTravels => StartMode is NetworkStartMode.Host or NetworkStartMode.Server or NetworkStartMode.Client;
    }
}
