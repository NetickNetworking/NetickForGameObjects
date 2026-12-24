using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Serialization;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    /// <summary>Which host-client clients run an object's code ahead of the server. Any prediction that changes its state is redone on every client.</summary>
    public enum NetworkPredictionMode
    {
        /// <summary>The client whose player drives it.</summary>
        InputOwner = 0,
        /// <summary>Every predicting client, whoever drives it.</summary>
        Everyone   = 1,
    }

    /// <summary>How the state owner answers another peer's state-ownership request.</summary>
    public enum StateOwnershipRequestPolicy
    {
        /// <summary>Refuse in a host-client session (Server, Host or Client), whether Authoritative is on or off; grant in a
        /// peer-to-peer session (Peer).</summary>
        Auto     = 0,
        /// <summary>Grant the first request.</summary>
        Grant    = 1,
        /// <summary>Refuse every request.</summary>
        Refuse   = 2,
        /// <summary>Call <see cref="NetworkBehaviour.OnStateOwnershipRequested"/> on the state owner's behaviours, which grant or refuse it.</summary>
        Explicit = 3,
    }

    /// <summary>Why this peer's state-ownership request ended without a takeover.</summary>
    public enum StateOwnershipRefusal
    {
        /// <summary>The state owner refused it.</summary>
        Refused = 0,
        /// <summary>It was not answered within StateOwnershipRequestTicks, or the object was disabled.</summary>
        Lapsed  = 1,
    }

    /// <summary>A networked GameObject: one object every peer shares, holding the networked state of its
    /// behaviours.</summary>
    [AddComponentMenu("Netick/Network Object")]
    [DisallowMultipleComponent]
    public sealed class NetworkObject : MonoBehaviour
    {
        // One entity: its behaviours' slices end to end, after a spawn pose (prefabs) or a scene identity (scene
        // objects).

        internal enum SyncState { ItsStateOwner, NotInterested, Hidden, Synced }

        [SerializeField, Tooltip("Custom: the interest group instances start in.")] private int _interestGroup;

        /// <summary>Set on the prefab: who receives it. Everyone, peers whose areas overlap its cell, or those in its <see cref="InterestGroup"/>.</summary>
        [FormerlySerializedAs("_BroadPhaseFilter")]
        public BroadPhaseFilter BroadPhaseFilter = BroadPhaseFilter.Global;

        /// <summary>AreaOfInterest: the layer (grid) this object is placed in.</summary>
        [FormerlySerializedAs("_AoILayer")]
        public int AoILayer;

        [Tooltip("Spawned instances survive scene switches and move into the new scene. Applies to prefab instances at the hierarchy root.")]
        [FormerlySerializedAs("_IsPersistent")]
        [SerializeField] private bool _isPersistent;
        [Tooltip("When the peer that owns this object's state leaves: destroy the object, or let the host take it over.")]
        [SerializeField] private NetickStateOwnerLeave _stateOwnerLeave              = NetickStateOwnerLeave.Destroy;
        [Tooltip("When the player driving this object (its input owner) leaves: keep the object, or destroy it.")]
        [SerializeField] private NetickInputOwnerLeave _inputOwnerLeave              = NetickInputOwnerLeave.Keep;
        [Tooltip("How the state owner answers another peer's state-ownership request. Auto refuses in a host-client session and grants " +
                 "in a peer-to-peer one; Explicit calls its scripts (OnStateOwnershipRequested), which grant or refuse it.")]
        [SerializeField] private StateOwnershipRequestPolicy _stateOwnershipRequests = StateOwnershipRequestPolicy.Auto;
        [Tooltip("Which predicting clients run this object's code ahead of the server: the one whose player drives it, or every client. " +
                 "With Everyone, it renders on each client's predicted timeline and its input-owner-only properties go to every peer.")]
        [FormerlySerializedAs("_PredictionMode")]
        [SerializeField] private NetworkPredictionMode _predictionMode               = NetworkPredictionMode.InputOwner;
        [Tooltip("Sync the pose a prefab instance is spawned at, so other peers place it there. Only for an object whose root has " +
                 "no NetworkTransform or NetworkRigidbody, which sync its pose themselves.")]
        [SerializeField] private bool _syncSpawnPose                                 = true;
        [SerializeField, Tooltip("The object a player drives: NetworkSandbox.GetPlayerObject finds it by its input owner.")] private bool _isPlayerObject;
        [Tooltip("Call this object's tick and render callbacks. Off, NetworkStart and NetworkDestroy still run, its state still replicates " +
                 "and its change callbacks and RPCs still arrive, but nothing is called per tick or per frame.")]
        [FormerlySerializedAs("_AddToNetworkLoop"), FormerlySerializedAs("AddToNetworkLoop")]
        [SerializeField] private bool _addToNetworkLoop                              = true;
        [Tooltip("Auto Get Prefabs puts this prefab in the prefab list. Turn it off for one the game registers itself.")]
        [SerializeField] private bool _addToPrefabList                               = true;
        [SerializeField] private int _sceneObjectId;   // editor-assigned identity of an object placed in a scene; 0 for prefab instances

        /// <summary>The entity type of its prefab's instances, assigned when a sandbox registers it; -1 = unregistered.</summary>
        [NonSerialized] internal int PrefabTypeId = -1;

        private const int               PoseWords     = 7;       // position, then rotation
        private const int               PosePositionQ = 1000;    // to a millimetre
        private const int               PoseRotationQ = 10000;
        private static readonly Vector3 Nowhere       = new(float.NaN, float.NaN, float.NaN);   // equal to no position

        private static readonly List<NetworkBehaviour>      _behaviours    = new();
        private static readonly List<NetickBehaviour>       _scripts       = new();
        private static readonly List<MonoBehaviour>         _gathered      = new();
        private static readonly List<NetworkEventsListener> _listeners     = new();
        private static readonly List<NetworkParentable>     _parented      = new();
        private static readonly List<NetworkBehaviour>      _appliers      = new();
        private static readonly List<NetworkObject>         _nestedScratch = new();
        private bool                                        _pickedActive;
        private bool                                        _cachedWithInactive;

        private NetworkPlayerId _shownInputOwner;
        private NetworkPlayerId _shownStateOwner;

        /// <summary>The state owner its behaviours were last told of. One received this frame is told after the frame's events.</summary>
        internal NetworkPlayerId ShownStateOwner { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _shownStateOwner; }

        private bool _hasAutoOnChanged, _hasRemoteOnChanged, _hasLocalOnChanged;

        // Life. Alive is cleared the instant a despawn starts, so a callback loop in flight skips the object.
        internal bool Alive;
        internal bool Retiring;
        internal bool Bound;
        internal bool StartPending;   // bound, NetworkStart to come: a proxy's after the rest of its batch, a spawn's at the end of the tick
        internal bool AwakePending;   // bound, NetworkAwake to come: a spawn's at once, a proxy's once the rest of its batch is bound
        internal bool SpawnedHere;
        internal int  BindSerial;     // counts bindings, so a cached reference knows its object was rebound

        // Ownership, cached for the per-tick loops; refreshed on spawn and on ownership events only.
        internal bool        CachedStateOwner;
        internal bool        CachedInputOwner;
        internal unsafe int* CachedStatePtr;

        internal bool SpawnPredictionParticipant;
        internal bool PredictedByAll;
        internal int  ResimIndex = -1;   // its place in the resimulated set; -1 = not in it
        internal uint PredictionResimFrame;
        internal bool ApplyQueued;

        internal NetworkPlayerId PlayerOf;
        internal NetworkPlayerId DrivenBy;
        internal int             DrivenIndex = -1;

        internal bool             InterestHidden;                   // outside this peer's interest: bound, but frozen
        internal NetworkTransform AreaSource;
        internal Vector3          AreaAt    = Nowhere;
        internal int              AreaGroup = -1;
        internal int              AreaIndex = -1;
        internal byte[]           AreaDivisors;                      // last distance sync divisor sent per peer; 0 = unset
        internal bool             ManualRates;                       // the game set a per-peer rate: distance leaves it alone

        internal NetworkObject   NestedRoot;
        internal NetworkObject[] Nested;

        internal NetickBehaviour[]       Scripts     = Array.Empty<NetickBehaviour>();
        internal NetworkEventsListener[] Listeners   = Array.Empty<NetworkEventsListener>();
        internal NetworkParentable[]     Parentables = Array.Empty<NetworkParentable>();
        internal NetworkBehaviour[]      Appliers    = Array.Empty<NetworkBehaviour>();
        internal Rigidbody[]             LocalBodies3D;
        internal Rigidbody2D[]           LocalBodies2D;
        internal int                     TotalStateWords;
        internal int                     InputOwnerOnlyWords;   // before the state-owner-only words; 0 = none
        internal int                     StateOwnerOnlyWords;   // at the end of its state; 0 = none
        internal int                     PoseWord    = -1;         // where its spawn pose is held; -1 = not held

        // Change callbacks. Shadow mirrors the last state seen, one managed array per object.
        internal int[] Shadow;
        internal bool  HasOnChanged;
        internal bool  PrimedOnChanged;   // the shadow holds what was shown; until then, the inspector values
        internal bool  CatchingUp;
        internal bool  CatchUpOnReceive;

        // Smoothing: a render block of three equal parts (values, errors, error baselines), each holding the behaviours' slices in state order.
        internal bool     HasSmooth;
        internal int      RenderFloats;
        internal float[]  RenderBlock;
        private float[]   _keptRender;
        internal int      ActiveIndex = -1;     // place among the objects drawn still moving; -1 = at rest, or not drawn since woken
        internal bool     NeedsDraw;
        internal bool     HasRenderError;
        internal uint     DrawVersion;
        internal double   DrawnTime;
        internal uint     ErrorBaselineFrame;
        internal uint     ErrorMeasuredFrame;
        internal Handover Handover;
        internal double   HandoverSince;
        internal bool     AwaitsClaim;
        internal Tick     ClaimAsked;

        /// <summary>Custom: the interest group, from 0. The prefab's is where instances start; the state owner may change it at any time.</summary>
        public int InterestGroup
        {
            get => Alive && BroadPhaseFilter == BroadPhaseFilter.Custom && IsValid ? Sandbox.World.Group(Entity) - 1 : _interestGroup;
            set
            {
                if (!Alive || !IsValid)
                    _interestGroup = value;
                else if (!IsStateOwner)
                    throw new InvalidOperationException("Only the state owner may change a spawned object's interest group.");
                else if (BroadPhaseFilter != BroadPhaseFilter.Custom)
                    throw new InvalidOperationException("Only an object with the Custom filter has an interest group to change.");
                else
                    Sandbox.World.SetGroup(Entity, Sandbox.InterestManagement.CustomGroup(value));
            }
        }

        /// <summary>Survives scene switches (prefab instances). Set it on the prefab only: every peer reads its own copy.</summary>
        public bool IsPersistent { get => NestedRoot != null ? NestedRoot.IsPersistent : _isPersistent && !IsSceneObject; set => _isPersistent = value; }

        /// <summary>What happens when this object's state owner leaves. Set it on the prefab: it is registered per prefab when a sandbox starts.</summary>
        public NetickStateOwnerLeave StateOwnerLeave { get => _stateOwnerLeave; set => _stateOwnerLeave = value; }

        /// <summary>What happens when this object's input owner leaves. Set it on the prefab.</summary>
        public NetickInputOwnerLeave InputOwnerLeave { get => _inputOwnerLeave; set => _inputOwnerLeave = value; }

        /// <summary>How the state owner answers <see cref="RequestStateOwnership"/>. Set it on the prefab, the same on every peer; a nested object
        /// follows its root.</summary>
        public StateOwnershipRequestPolicy StateOwnershipRequests
        {
            get => NestedRoot != null ? NestedRoot.StateOwnershipRequests : _stateOwnershipRequests;
            set => _stateOwnershipRequests = value;
        }

        /// <summary>Which predicting clients run this object's code ahead of the server. Set it on the prefab, the same on every peer.</summary>
        public NetworkPredictionMode PredictionMode { get => _predictionMode; set => _predictionMode = value; }

        /// <summary>Sync the spawn pose, for a root without NetworkTransform or NetworkRigidbody. Set on the prefab: it shapes the layout.</summary>
        public bool SyncSpawnPose { get => _syncSpawnPose; set => _syncSpawnPose = value; }

        /// <summary>Set on the prefab: <see cref="NetworkSandbox.GetPlayerObject"/> finds it by input owner. In peer-to-peer, a peer's first one while it has
        /// none is its player object until destroyed.</summary>
        public bool IsPlayerObject { get => _isPlayerObject; set => _isPlayerObject = value; }

        /// <summary>Whether instances start in the loop; see <see cref="NetworkSandbox.AddToLoop"/> and <see cref="NetworkSandbox.RemoveFromLoop"/>.</summary>
        public bool AddToNetworkLoop { get => _addToNetworkLoop; set => _addToNetworkLoop = value; }

        /// <summary>Auto Get Prefabs puts this prefab in the prefab list. Off for one the game registers itself.</summary>
        public bool AddToPrefabList { get => _addToPrefabList; set => _addToPrefabList = value; }

        public NetworkSandbox Sandbox { get; internal set; }
        public NetickEntityId Entity  { get; internal set; }

        /// <summary>Spawned, alive, and not being destroyed; false once despawn begins, even if a later entity reuses its id.</summary>
        public bool IsValid { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Alive && !Retiring && Bound && HasWorld && Sandbox.World.IsValidEntity(Entity); }

        /// <summary>Unique in the session and alike on every peer; -1 until spawned or, if predicted, confirmed. A later object may reuse it,
        /// but a <see cref="NetworkObjectRef"/> never resolves to that one.</summary>
        public int Id { get; internal set; } = -1;

        /// <summary>See <see cref="NetworkSandbox.IsServer"/>.</summary>
        public bool IsServer { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox.IsServer; }
        public bool IsClient { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => !Sandbox.IsServer; }

        /// <summary>Its prefab's list index, or a number from its registered key; -1 for an object not spawned from a prefab.</summary>
        public int PrefabId => PrefabTypeId > 0 ? PrefabTypeId - 1 : -1;

        /// <summary>The <see cref="NetworkSandbox.AuthoritativeTick"/> at which this peer spawned or received the object (late joiners: received).</summary>
        public Tick SpawnTick { get; private set; }

        /// <summary>Unique within its scene; -1 when this is not a scene object.</summary>
        public int  SceneId       => _sceneObjectId != 0 ? _sceneObjectId : -1;
        /// <summary>Placed in a scene rather than spawned from a prefab.</summary>
        public bool IsSceneObject => _sceneObjectId != 0;

        /// <summary>The sandbox's own GameObject, from its sandbox prefab: it lives as long as the sandbox.</summary>
        public bool IsSandboxObject { get; private set; }

        /// <summary>A NetworkObject inside a spawned prefab instance, below its root. It is spawned, owned and despawned with the root.</summary>
        public bool IsNested => NestedRoot != null;

        /// <summary>The prefab instance's root for a nested object; this object otherwise.</summary>
        public NetworkObject Root => NestedRoot != null ? NestedRoot : this;

        public NetworkBehaviour[] NetworkedBehaviours { get; private set; } = Array.Empty<NetworkBehaviour>();

        public bool IsStateOwner => HasWorld && !Sandbox.IsReplaySandbox && Sandbox.World.IsStateOwner(Entity);

        /// <summary>Peer currently authoring this object's state; differs from the peer that spawned it after a transfer.</summary>
        public NetworkPlayerId StateOwner => Sandbox.World.StateOwner(Entity);

        /// <summary>Peer providing input to this object; Invalid when none. Synced to everyone.</summary>
        public NetworkPlayerId InputOwner => Sandbox.World.InputOwner(Entity);

        /// <summary>True if the local peer provides input for this object. Peer-to-peer: its own player object, while it owns it.</summary>
        public bool IsInputOwner => Sandbox.IsLocalPeer(InputOwner) && (Sandbox.StartMode != NetworkStartMode.Peer || IsStateOwner);

        /// <summary>This peer owns it, or predicts it (drives it, spawned it by prediction, or all clients predict it). Proxies tick on a predicting
        /// client too, so code only these peers may run checks this.</summary>
        public bool IsPredicted { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox is not null && (CachedStateOwner || PredictedHere); }

        /// <summary>This peer neither owns the object nor drives it: it shows the state it receives.</summary>
        public bool IsProxy { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox is not null && !IsStateOwner && !IsInputOwner; }

        /// <summary>True while this locally created spawn is awaiting the server's result.</summary>
        public bool  IsPredictedSpawn => HasWorld && Sandbox.World.IsPredictedSpawn(Entity);
        public Tick  PredictionTick   { get; internal set; }
        public ulong PredictionKey    { get; internal set; }

        /// <summary>This peer is receiving the object's state. False while it is outside this peer's interest.</summary>
        public bool IsInterested => !InterestHidden;

        /// <summary>This peer calls the object's tick and render callbacks. Each peer decides for itself.</summary>
        public bool IsInNetworkLoop { get; internal set; }

        /// <summary>Showing a replay; see <see cref="NetworkBehaviour.IsReplay"/>.</summary>
        public bool IsReplay { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox is not null && Sandbox.IsReplaySandbox; }

        /// <summary>The bytes <see cref="CopyStateTo"/> writes.</summary>
        public int StateBytes
        {
            get
            {
                int bytes = 0;
                for (int i = 0; i < NetworkedBehaviours.Length; i++)
                    bytes += NetworkedBehaviours[i].StateBytes;
                return bytes;
            }
        }

        internal NetId NetId => Sandbox.World.NetId(Entity);

        internal Vector3 AreaPosition => CachedStateOwner && !float.IsNaN(AreaAt.x) ? AreaAt : AreaSource != null ? AreaSource.transform.position : transform.position;

        internal bool PredictedHere { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox is not null && !CachedStateOwner && (CachedInputOwner || SpawnPredictionParticipant || PredictedByAll); }

        internal bool Runs => Alive && !StartPending && IsInNetworkLoop && !InterestHidden && gameObject.activeInHierarchy;

        internal bool Running;

        /// <summary>The timeline it renders from; a predicted spawn stays local after confirmation, as it still resimulates.</summary>
        internal bool UsesLocalTimeline => CachedStateOwner || CachedInputOwner || SpawnPredictionParticipant || PredictedByAll;

        internal bool NeedsRemoteOnChanged => _hasRemoteOnChanged || (_hasAutoOnChanged && !UsesLocalTimeline);

        internal bool WatchesLive => _hasLocalOnChanged || (_hasAutoOnChanged && UsesLocalTimeline);

        public T GetBehaviour<T>() where T : NetworkBehaviour
        {
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
                if (NetworkedBehaviours[i] is T t)
                    return t;
            return null;
        }

        /// <summary>The behaviour with this <see cref="NetworkBehaviour.BehaviourId"/>, if it is a T; null otherwise.</summary>
        public T GetBehaviourById<T>(int id) where T : NetworkBehaviour => BehaviourAt(id) as T;

        /// <summary>Request state ownership of an active object this peer sees; true while pending, false if it cannot be made (entity limit
        /// included, and while the state owner's last refusal of this peer, or a grant whose request lapsed, is still visible). The state owner answers as its
        /// <see cref="StateOwnershipRequests"/> says; <see cref="NetworkBehaviour.OnStateOwnershipRefused"/> reports a refusal, or a request that
        /// lapsed after StateOwnershipRequestTicks. Calling again while pending restarts it.</summary>
        public bool RequestStateOwnership()
        {
            if (NestedRoot != null)
                return NestedRoot.RequestStateOwnership();
            if (!Alive || Retiring || !IsValid || Sandbox.IsSpectator || !Sandbox.World.RequestStateOwnership(Entity))
                return false;
            Sandbox.Sim.AwaitClaim(this);
            if (Nested != null)
                foreach (NetworkObject child in Nested)
                    if (child.Alive && !child.Retiring && child.IsValid && Sandbox.World.RequestStateOwnership(child.Entity))
                        Sandbox.Sim.AwaitClaim(child);
            return true;
        }

        /// <summary>[State owner] Grant <paramref name="requester"/>'s pending state-ownership request: this peer stops authoring the object and the
        /// requester takes over from its current state. False when there is no request from it to answer. A prefab instance changes hands whole.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool GrantStateOwnership(NetworkPlayerId requester) => Answer(requester, grant: true);

        /// <summary>[State owner] Refuse <paramref name="requester"/>'s pending state-ownership request; the requester's
        /// <see cref="NetworkBehaviour.OnStateOwnershipRefused"/> follows. False when there is no request from it to answer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool RefuseStateOwnership(NetworkPlayerId requester) => Answer(requester, grant: false);

        private bool Answer(NetworkPlayerId requester, bool grant)
        {
            if (NestedRoot != null)
                return NestedRoot.Answer(requester, grant);
            if (!Alive || Retiring || !IsValid || !AnswerEntity(Entity, requester, grant))
                return false;
            if (Nested != null)
                foreach (NetworkObject child in Nested)
                    if (child.Alive && !child.Retiring && child.IsValid)
                        AnswerEntity(child.Entity, requester, grant);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool AnswerEntity(NetickEntityId entity, NetworkPlayerId requester, bool grant)
            => grant ? Sandbox.World.GrantStateOwnership(entity, requester) : Sandbox.World.RefuseStateOwnership(entity, requester);

        /// <summary>[State owner] Set the input owner; Invalid clears it. Not in peer-to-peer, where a peer reads its own input on what it owns.</summary>
        public void SetInputOwner(NetworkPlayerId peer)
        {
            if (!Alive || Retiring || !IsValid)
                return;
            if (Sandbox.StartMode == NetworkStartMode.Peer)
                throw new InvalidOperationException(NetworkSandbox.NoInputOwnersInP2P);
            if (!IsStateOwner)
                throw new InvalidOperationException("Only the state owner may set the input owner.");
            Sandbox.CheckDrives(peer);
            NetworkPlayerId was = InputOwner;
            Sandbox.World.SetInputOwner(Entity, peer);
            Sandbox.TrackInputOwner(this, was, peer);
        }

        /// <summary>[State owner, or a host passing it on] Show or hide it for one peer, whatever its group says. Needs per-peer rates.</summary>
        public void SetInterest(NetworkPlayerId peer, bool interested) => SetSyncDivisor(peer, interested ? 1 : 0);

        /// <summary>[State owner] Take the AoI cell from the position now, after moving it without <see cref="NetworkTransform.UseForAOIPosition"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void UpdateAoI() => UpdateAoI(transform.position);

        /// <summary>[State owner] AreaOfInterest: put the object in the cell <paramref name="position"/> is in.</summary>
        public void UpdateAoI(Vector3 position)
        {
            if (Alive && CachedStateOwner && BroadPhaseFilter == BroadPhaseFilter.AreaOfInterest && IsValid)
                Sandbox.InterestManagement.Moved(this, position);
        }

        /// <summary>[State owner, or a host passing it on] Sync it to one peer every Nth tick (0 never). Needs per-peer rates; distance rates then leave it alone.</summary>
        public void SetSyncDivisor(NetworkPlayerId peer, int divisor)
        {
            if (!Alive || Retiring || !IsValid)
                return;
            if (!Sandbox.InterestManagement.PerPeerRates)
            {
                Sandbox.LogWarning("Per-peer rates are not enabled for this sandbox (Per Peer Rates in its Netick Config).", this);
                return;
            }

            ManualRates = true;
            Sandbox.World.SetSyncDivisor(Entity, peer, divisor);
        }

        public void CopyStateTo(Span<byte> destination)
        {
            for (int i = 0, at = 0; i < NetworkedBehaviours.Length; at += NetworkedBehaviours[i++].StateBytes)
                NetworkedBehaviours[i].CopyStateTo(destination.Slice(at));
        }

        public void SetStateFrom(ReadOnlySpan<byte> source)
        {
            for (int i = 0, at = 0; i < NetworkedBehaviours.Length; at += NetworkedBehaviours[i++].StateBytes)
                NetworkedBehaviours[i].SetStateFrom(source.Slice(at));
        }

        public void ClearState()
        {
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
                NetworkedBehaviours[i].ClearState();
        }

        /// <summary>Where this object's state sits in this peer's world state; see <see cref="EntityStateRef"/>.</summary>
        public EntityStateRef GetStateRef()
        {
            if (!Bound || !HasWorld || !Sandbox.World.StateLocation(Entity, out int block, out long offset))
                throw new InvalidOperationException("The object has no state: it is not spawned.");
            return new EntityStateRef(Sandbox.World.StateBytes(Entity), offset, block);
        }

        /// <summary>Every behaviour's state from <paramref name="worldState"/>, a copy of block <see cref="EntityStateRef.BlockIndex"/> made on this
        /// peer with <see cref="NetworkSandbox.CopyWorldStateTo(int, Span{byte})"/>; as <see cref="SetStateFrom(ReadOnlySpan{byte})"/>.</summary>
        public void SetStateFrom(EntityStateRef stateRef, ReadOnlySpan<byte> worldState)
        {
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
                NetworkedBehaviours[i].SetStateFrom(NetworkedBehaviours[i].RefIn(stateRef), worldState);
        }

        /// <summary><see cref="SetStateFrom(EntityStateRef, ReadOnlySpan{byte})"/> from a block copy at <paramref name="worldState"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void SetStateFrom(EntityStateRef stateRef, byte* worldState)
            => SetStateFrom(stateRef, new ReadOnlySpan<byte>(worldState, checked((int)Sandbox.GetWorldStateBlockSize())));

        /// <summary>Make this the sandbox object. One added at runtime is predicted by every client.</summary>
        internal void MakeSandboxObject(bool added)
        {
            IsSandboxObject = true;
            _isPersistent   = true;
            _syncSpawnPose  = false;
            if (added)
                _predictionMode = NetworkPredictionMode.Everyone;
        }

        internal void ClearSceneIdentity()     => _sceneObjectId = 0;
        internal void SetSceneIdentity(int id) => _sceneObjectId = id;

        internal NetId ReferenceId()
        {
            if (!IsValid)
                throw new InvalidOperationException($"'{name}' is not spawned or is being destroyed, so it cannot be referenced over the network.");
            return NetId;
        }

        internal NetworkBehaviour BehaviourAt(int index) => (uint)index < (uint)NetworkedBehaviours.Length ? NetworkedBehaviours[index] : null;

        /// <summary>The NetworkObjects below this root, in hierarchy order: the same on every peer.</summary>
        internal NetworkObject[] GatherNested()
        {
            bool inScene = gameObject.scene.IsValid();
            if (Nested != null && inScene)
                return Nested;
            GetComponentsInChildren(true, _nestedScratch);
            _nestedScratch.Remove(this);
            NetworkObject[] found = _nestedScratch.Count > 0 ? _nestedScratch.ToArray() : Array.Empty<NetworkObject>();
            _nestedScratch.Clear();
            if (!inScene)
                return found;
            Nested = found;
            foreach (NetworkObject n in Nested)
                n.NestedRoot = this;
            return Nested;
        }

        internal void CacheBehaviours(bool includeInactive, int headerWords = 0)
        {
            // An instance keeps its first behaviours, so a pooled one with children turned off lays out like a new one; a prefab asset is reread.
            if ((includeInactive && !_cachedWithInactive) || (!includeInactive && !_pickedActive) || !gameObject.scene.IsValid())
            {
                _behaviours.Clear();
                _scripts.Clear();
                _listeners.Clear();
                Gather(includeInactive);
                NetworkedBehaviours = Keep(NetworkedBehaviours, _behaviours);
                Scripts             = Keep(Scripts, _scripts);
                Listeners           = Keep(Listeners, _listeners);
                _pickedActive       = !includeInactive;
                _cachedWithInactive = includeInactive;
            }

            int off = 0, rf = 0;
            HasOnChanged = _hasAutoOnChanged = _hasRemoteOnChanged = _hasLocalOnChanged = HasSmooth = false;
            AreaSource   = null;
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
            {
                NetworkBehaviour b = NetworkedBehaviours[i];
                b.BehaviourId = i;
                b.PrepareLayout();
                if (BroadPhaseFilter == BroadPhaseFilter.AreaOfInterest && AreaSource is null && b is NetworkTransform { UseForAOIPosition: true } nt)
                    AreaSource = nt;
                if ((b.NetworkCallbacks & Callbacks.NetcodeIntoGameEngine) != 0)
                {
                    int at = _appliers.Count;
                    while (at > 0 && ExecutionOrders.Compare(_appliers[at - 1], b) > 0)
                        at--;
                    _appliers.Insert(at, b);
                }

                b.StateOffsetWords = off;
                off                += SizeWords(b, b.StateSizeBytes, nameof(b.StateSizeBytes));
                int block = b.RenderBlockFloats();
                b.RenderOffsetFloats = rf;
                rf                   += block;
                HasSmooth            |= block > 0;
                OnChangedEntry[] table = b.OnChangedTable;
                if (table == null)
                    continue;
                HasOnChanged = true;
                for (int k = 0; k < table.Length; k++)
                {
                    _hasAutoOnChanged   |= table[k].Source == OnChangedSource.Auto;
                    _hasRemoteOnChanged |= table[k].Source == OnChangedSource.Remote;
                    _hasLocalOnChanged  |= table[k].Source == OnChangedSource.Local;
                }
            }

            Appliers = Keep(Appliers, _appliers);
            _appliers.Clear();
            // The spawn pose and parents follow the behaviours: words written rarely would push the state a tick changes into a second block.
            bool nested = NestedRoot != null;
            bool pose   = _syncSpawnPose && !IsSceneObject && !nested && !TryGetComponent(out NetworkTransform _);
            PoseWord = pose ? off : -1;
            off      += pose ? PoseWords : 0;
            // A parent for each parentable that networks one. A nested object moves with its root, and the sandbox object keeps its place.
            bool parenting = !nested && !IsSandboxObject;
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
                if (NetworkedBehaviours[i] is NetworkParentable p)
                {
                    p.NoteHome();
                    p.EntryWord = parenting && p.WantsParent ? off : -1;
                    if (p.EntryWord < 0)
                        continue;
                    off += ParentEntry.Words;
                    _parented.Add(p);
                }

            Parentables = Keep(Parentables, _parented);
            _parented.Clear();
            // A scene or nested object's header ends what every peer receives, so a receiver finds it from the entity's sizes alone
            // (Simulation.EntityHeader): before the input-owner-only slices, or after them when every client predicts the object.
            bool predictedByAll = _predictionMode == NetworkPredictionMode.Everyone;
            off += predictedByAll ? 0 : headerWords;
            // Input-owner-only slices follow every shared slice and state-owner-only slices follow them, so the object has one tail.
            int shared = off;
            foreach (NetworkBehaviour b in NetworkedBehaviours)
            {
                b.InputOwnerOnlyOffsetWords = off;
                off                         += SizeWords(b, b.InputOwnerOnlySizeBytes, nameof(b.InputOwnerOnlySizeBytes));
            }

            InputOwnerOnlyWords = off - shared;
            off                 += predictedByAll ? headerWords : 0;
            int own = off;
            foreach (NetworkBehaviour b in NetworkedBehaviours)
            {
                b.StateOwnerOnlyOffsetWords = off;
                off                         += SizeWords(b, b.StateOwnerOnlySizeBytes, nameof(b.StateOwnerOnlySizeBytes));
            }

            // An object with no state still needs its entity; core entities cannot be empty.
            TotalStateWords     = off > 0 ? off : 1;
            StateOwnerOnlyWords = off - own;
            RenderFloats        = rf;
            if (HasOnChanged && (Shadow == null || Shadow.Length < TotalStateWords))
                Shadow = new int[TotalStateWords];
        }

        private static int SizeWords(NetworkBehaviour b, int bytes, string what)
            => bytes >= 0 ? (bytes + 3) / 4 : throw new InvalidOperationException($"{b.GetType().Name}.{what} cannot be negative.");

        /// <summary>The shadow for the first change-callback visit: the prefab's or scene's values, so it fires for what differs.
        /// Peers without the input-owner-only or state-owner-only part hold zeros there.</summary>
        internal unsafe void LoadDefaultShadow()
        {
            Array.Clear(Shadow, 0, Shadow.Length);
            fixed (int* shadow = Shadow)
                foreach (NetworkBehaviour b in NetworkedBehaviours)
                    if (b.OnChangedTable != null)
                        try
                        {
                            b.WriteDefaultsInto(shadow);
                        }
                        catch (Exception e)
                        {
                            NetworkSandbox.LogBehaviourException(e, b);
                        }

            bool tailHere = CachedStateOwner || CachedInputOwner || _predictionMode == NetworkPredictionMode.Everyone;
            int  kept     = TotalStateWords - StateOwnerOnlyWords;
            if (InputOwnerOnlyWords > 0 && !tailHere)
                Array.Clear(Shadow, kept - InputOwnerOnlyWords, InputOwnerOnlyWords);
            if (StateOwnerOnlyWords > 0 && !CachedStateOwner)
                Array.Clear(Shadow, kept, StateOwnerOnlyWords);
        }

        /// <summary>The bytes ending its state that only the input owner receives, given when its entity is created. An object every
        /// client predicts needs that state on every client.</summary>
        internal int InputOwnerOnlyBytes => _predictionMode == NetworkPredictionMode.Everyone ? 0 : InputOwnerOnlyWords * 4;

        internal int StateOwnerOnlyBytes => StateOwnerOnlyWords * 4;

        internal unsafe void WriteSpawnPose()
        {
            int* p = PoseWord >= 0 ? CachedStatePtr : null;
            if (p == null)
                return;
            UnityQuantization.WriteVector3(p + PoseWord, transform.position, PosePositionQ);
            UnityQuantization.WriteQuaternion(p + PoseWord + 3, transform.rotation, PoseRotationQ);
        }

        internal unsafe void ApplySpawnPose()
        {
            int* p = PoseWord >= 0 ? CachedStatePtr : null;
            if (p == null)
                return;
            p += PoseWord;
            if (p[6] == 0)
                return;   // never written: a written rotation names the component it leaves out
            transform.SetPositionAndRotation(UnityQuantization.ReadVector3(p, PosePositionQ), UnityQuantization.ReadQuaternion(p + 3, PoseRotationQ));
        }

        internal void AllocRender()
        {
            Handover       = Handover.None;
            HasRenderError = false;
            DrawVersion++;
            if (RenderFloats <= 0)
                return;
            if (_keptRender == null || _keptRender.Length != RenderFloats * 3)
                _keptRender = new float[RenderFloats * 3];
            else
                Array.Clear(_keptRender, 0, _keptRender.Length);
            RenderBlock = _keptRender;
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
                NetworkedBehaviours[i].RenderBlock = RenderBlock;
        }

        internal void FreeRender()
        {
            RenderBlock    = null;
            HasRenderError = false;
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
                NetworkedBehaviours[i].RenderBlock = null;
        }

        internal unsafe void Bind(NetworkSandbox sandbox, NetickEntityId entity)
        {
            Sandbox                    = sandbox;
            Entity                     = entity;
            CachedStatePtr             = sandbox.HasWorld ? (int*)sandbox.World.StatePtr(entity) : null;
            Bound                      = true;
            Alive                      = true;
            Retiring                   = false;
            InterestHidden             = false;
            SpawnPredictionParticipant = false;
            PredictedByAll             = false;
            StartPending               = true;
            AwakePending               = true;
            SpawnedHere                = false;
            IsInNetworkLoop            = _addToNetworkLoop;
            ResimIndex                 = -1;
            PredictionResimFrame       = 0;
            PredictionTick             = 0;
            PredictionKey              = 0;
            DrawVersion                = 1;
            HasRenderError             = false;
            if (AreaDivisors != null)
                Array.Clear(AreaDivisors, 0, AreaDivisors.Length);
            SpawnTick = sandbox.AuthoritativeTick;
            foreach (NetworkParentable p in Parentables)
                p.ResetParent();
            PrimedOnChanged  = false;
            CatchingUp       = false;
            CatchUpOnReceive = false;
            foreach (NetworkBehaviour b in NetworkedBehaviours)
            {
                (b.Sandbox, b.Object) = (sandbox, this);
                b.InvalidateState();
            }

            foreach (NetickBehaviour s in Scripts)
                (s.Sandbox, s.Object) = (sandbox, this);
            BindSerial++;
            sandbox.Sim?.ResolveReferencesTo(this);
        }

        internal unsafe void Unbind()
        {
            Bound               = false;
            CachedStateOwner    = false;
            CachedInputOwner    = false;
            CachedStatePtr      = null;
            HasRenderError      = false;
            (AreaAt, AreaGroup) = (Nowhere, -1);
            for (int i = 0; i < NetworkedBehaviours.Length; i++)
                NetworkedBehaviours[i].InvalidateState();
        }

        /// <summary>Re-read ownership into the cached flags: two native calls, so at spawn and on ownership events only, never per tick.</summary>
        internal void RefreshOwnership(bool keepArea = false)
        {
            bool owned = IsStateOwner;
            if (!keepArea && owned && !CachedStateOwner)   // another peer may have moved it to a cell since
            {
                (AreaAt, AreaGroup) = (Nowhere, -1);
                if (AreaDivisors != null)
                    Array.Clear(AreaDivisors, 0, AreaDivisors.Length);
            }

            CachedStateOwner = owned;
            CachedInputOwner = IsInputOwner;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void CapturedAt(Vector3 position)
        {
            if (position != AreaAt && CachedStateOwner)
                Sandbox.InterestManagement.Moved(this, position);
        }

        internal NetickInterpSource TimelineFor(InterpolationSource source)
            => source == InterpolationSource.Local || (source != InterpolationSource.Remote && UsesLocalTimeline) ? NetickInterpSource.Local : NetickInterpSource.Remote;

        internal SyncState SyncStateFor(NetworkPlayerId peer, long link, out int every)
        {
            every = 1;
            NetickWorld w = Sandbox.World;
            if (peer == StateOwner)
                return SyncState.ItsStateOwner;
            int group = w.Group(Entity);
            if (group != 0 && !w.GroupInterest(link, group))   // group 0 reaches everyone
                return SyncState.NotInterested;
            if (Sandbox.CoreConfig.SyncDivisors)
                every = w.SyncDivisor(Entity, peer);
            return every == 0 ? SyncState.Hidden : SyncState.Synced;
        }

        internal void InvokeReset() => CallEach(NetworkedBehaviours, static b => b.ResetState());

        /// <summary>One engine-to-state capture at spawn, so the first replication carries the real transform.</summary>
        internal void InvokeCapture() => CallEach(NetworkedBehaviours, static b => b.GameEngineIntoNetcode());

        internal void InvokeNetworkReset() => CallEach(NetworkedBehaviours, static b => b.NetworkReset());

        internal void InvokeAwake()
        {
            CallEach(NetworkedBehaviours, static b => b.NetworkAwake());
            CallEach(Scripts, static s => s.NetworkAwake());
        }

        internal void InvokeInputOwnerLeft() => CallEach(NetworkedBehaviours, static b => b.OnInputOwnerLeft());
        internal void InvokeStateOwnershipRequested(NetworkPlayerId requester)
            => CallEach(NetworkedBehaviours, static (b, r) => b.OnStateOwnershipRequested(r), requester);
        internal void InvokeStateOwnershipRefused(StateOwnershipRefusal reason) => CallEach(NetworkedBehaviours, static (b, r) => b.OnStateOwnershipRefused(r), reason);

        internal void InvokeStart()
        {
            _shownInputOwner = NetworkPlayerId.Invalid;   // an input owner it starts with is reported after its batch starts
            _shownStateOwner = StateOwner;
            CallEach(NetworkedBehaviours, static b => b.NetworkStart());
            CallEach(Scripts, static s => s.NetworkStart());
        }

        internal void InvokeDestroy(bool callbacks = true)
        {
            if (callbacks)
            {
                CallEach(NetworkedBehaviours, static b => b.NetworkDestroy());
                CallEach(Scripts, static s => s.NetworkDestroy());
            }

            CallEach(NetworkedBehaviours, static b => b.Teardown());
        }

        internal void ReportInputOwner() => ReportIfChanged(ref _shownInputOwner, InputOwner, static (b, was) => b.OnInputOwnerChanged(was));
        internal void ReportStateOwner() => ReportIfChanged(ref _shownStateOwner, StateOwner, static (b, was) => b.OnStateOwnerChanged(was));

        // False once the sandbox's world is gone: scene objects outlive the sandbox that networked them.
        private bool HasWorld { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox is not null && Sandbox.HasWorld; }

        // The state owner's activation in the hierarchy is the object's network enable state; proxies mirror it.
        private void OnEnable()  => ActivationChanged();
        private void OnDisable() => ActivationChanged();

        private void ActivationChanged()
        {
            if (Alive && !Retiring && HasWorld)
                Sandbox.Sim.OnActivationChanged(this);
        }

        /// <summary>The hierarchy's behaviours and listeners, in order, alike on all peers; not nested objects, nor inactive ones unless asked.</summary>
        private void Gather(bool includeInactive)
        {
            GetComponentsInChildren(true, _gathered);   // one query: visiting each child costs several times as much
            bool nests = false;
            for (int i = 0; i < _gathered.Count; i++)
                nests |= _gathered[i] is NetworkObject o && !ReferenceEquals(o, this);
            if (nests)
            {
                _gathered.Clear();
                OwnComponents(transform, _gathered);
            }

            for (int i = 0; i < _gathered.Count; i++)
                if (!includeInactive && (_gathered[i] == null || InactiveBelow(_gathered[i].transform, transform)))
                    continue;
                else if (_gathered[i] is NetworkBehaviour networked)
                    _behaviours.Add(networked);
                else if (_gathered[i] is NetickBehaviour script && !(script is PhysicsSimulationStep))
                    _scripts.Add(script);
                else if (_gathered[i] is NetworkEventsListener listener)
                    _listeners.Add(listener);
            _gathered.Clear();
        }

        private static T[] Keep<T>(T[] have, List<T> now) where T : class
        {
            bool same = have != null && have.Length == now.Count;
            for (int i = 0; same && i < have.Length; i++)
                same = ReferenceEquals(have[i], now[i]);
            return same ? have : now.Count > 0 ? now.ToArray() : Array.Empty<T>();
        }

        private void ReportIfChanged(ref NetworkPlayerId shown, NetworkPlayerId now, Action<NetworkBehaviour, NetworkPlayerId> call)
        {
            if (StartPending || now == shown)
                return;   // NetworkStart reads the state and input owners it starts with
            NetworkPlayerId previous = shown;
            shown = now;
            CallEach(NetworkedBehaviours, call, previous);
        }

        // One behaviour's exception is logged against it, and the others still run.
        internal static void CallEach<T>(T[] behaviours, Action<T> call) where T : NetickBehaviour => CallEach(behaviours, static (b, c) => c(b), call);

        internal static void CallEach<T, TArg>(T[] behaviours, Action<T, TArg> call, TArg arg) where T : NetickBehaviour
        {
            for (int i = 0; i < behaviours.Length; i++)
                try
                {
                    call(behaviours[i], arg);
                }
                catch (Exception e)
                {
                    NetworkSandbox.LogBehaviourException(e, behaviours[i]);
                }
        }
    }
}
