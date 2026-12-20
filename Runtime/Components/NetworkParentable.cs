using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>Whether a <see cref="NetworkParentable"/> syncs its parent.</summary>
    public enum ParentSync
    {
        /// <summary>On for the one on its object's own GameObject, off deeper in the prefab.</summary>
        Auto,
        On,
        Off,
    }

    internal struct ParentEntry
    {
        internal const int Words     = 3;
        private const uint StaysBit  = 0x80000000u;
        private const uint TargetMax = 0x7FFFFFFFu;

        public uint Id, Generation, Target;   // Target: the part's BehaviourId + 1, 0 for the object itself

        public bool IsHome      => Id == 0;
        public int  TargetIndex => (int)(Target & TargetMax);
        public bool Stays       => (Target & StaysBit) != 0;

        public static ParentEntry Home(bool stays) => new() { Target = stays ? StaysBit : 0u };

        public static ParentEntry Of(NetworkObject parent, int target, bool stays)
            => new() { Id = (uint)parent.Id, Generation = parent.NetId.Generation, Target = (uint)target | (stays ? StaysBit : 0u) };

        public static unsafe ParentEntry Read(uint* p) => new() { Id = p[0], Generation = p[1], Target = p[2] };

        public unsafe void Write(uint* p)
        {
            p[0] = Id;
            p[1] = Generation;
            p[2] = Target;
        }

        public bool SamePlace(in ParentEntry other)
            => Id == other.Id && (Id == 0 || (Generation == other.Generation && TargetIndex == other.TargetIndex));
    }

    /// <summary>A transform whose parent every peer shares. <see cref="SetParent"/> puts it under another
    /// spawned object, or under a part of one, on every peer; null takes it home, back to its place in
    /// the prefab, or into the scene for the one on its object's own GameObject. Each one in a prefab has a
    /// parent of its own. <see cref="NetworkTransform"/> is one, and a component that syncs a pose of its
    /// own can derive from it.
    ///
    /// <para>A derived component keeps its pose relative to <see cref="PoseParent"/>. A parent change
    /// counts as a teleport, so its interpolated properties snap rather than glide across it.</para></summary>
    [AddComponentMenu("Netick/Network Parentable")]
    [DisallowMultipleComponent]
    public class NetworkParentable : NetworkBehaviour
    {
        [SerializeField, Tooltip("Whether this transform's parent is networked. Auto: on for the one on its object's own GameObject, " +
                                 "off deeper in the prefab. Every peer must use the same.")]
        private ParentSync _syncParent = ParentSync.Auto;

        /// <summary>Whether this transform's parent is networked. Set it on the prefab: every peer must agree.</summary>
        public ParentSync SyncParent
        {
            get => _syncParent;
            set => _syncParent = value;
        }

        /// <summary>The object this transform is under, as this peer has it: null at home, or while that
        /// object is not on this peer. <c>transform.parent</c> is the part of it.</summary>
        public NetworkObject Parent { get; private set; }

        /// <summary>The transform this behaviour's pose is relative to: its parent, its place in the prefab,
        /// or null for the scene, which is where the one on its object's own GameObject is at home.</summary>
        protected Transform PoseParent => EntryWord >= 0 && Shown.IsHome && _onObject ? null : CachedTransform.parent;

        /// <summary>Put this transform under <paramref name="parent"/> on every peer: the root of a spawned
        /// object, or a transform in one that holds a network behaviour. Null takes it home. Its state owner
        /// calls it, or a client predicting the object, from the <c>NetworkFixedUpdate</c> it simulates: the
        /// change shows at once, is taken back when the server's state arrives, and is made again by the
        /// resimulation if the server agrees. Every other peer moves its copy as the state owner did, keeping the
        /// world pose or the local one.</summary>
        public unsafe void SetParent(Transform parent, bool worldPositionStays = true)
        {
            NetworkObject o = Object;
            if (o == null || !o.IsValid)
                throw new InvalidOperationException($"'{name}' is not spawned.");
            if (EntryWord < 0)
                throw new InvalidOperationException(o.IsNested ? $"'{name}' is in nested '{o.name}', which moves with its root."
                                                    : o.IsSandboxObject ? $"'{name}' is on the sandbox object, which keeps its place."
                                                    : $"Sync Parent is off on '{name}'.");
            bool predicted = !o.IsStateOwner;
            if (predicted && !Sandbox.Sim.PredictsParentOf(o))
                throw new InvalidOperationException($"Only the state owner of '{o.name}' can change the parent of '{name}', or a client predicting it, " +
                                                    "from the NetworkFixedUpdate it simulates.");
            NetworkObject holder = null;
            ParentEntry   entry  = parent == null ? ParentEntry.Home(worldPositionStays) : TargetOf(parent, worldPositionStays, out holder);
            uint*         p      = (uint*)o.CachedStatePtr + EntryWord;
            bool          moved  = !entry.SamePlace(ParentEntry.Read(p));
            entry.Write(p);
            if (moved)
                CountJump();
            if (predicted)
                Sandbox.Sim.ParentPredicted(this);
            PlaceUnder(holder, parent, entry, found: true, worldPositionStays);
        }

        internal int               EntryWord     = -1;            // its parent in the object's state; -1 = not networked
        internal ParentEntry       Shown;
        internal bool              ParentFound   = true;
        internal bool              ParentQueued;
        internal Tick              ParentDue     = Tick.Invalid;
        internal bool              ParentTrailing;
        internal bool              ParentPredicted;
        internal int               AwaitedParent = -1;            // the Id of the absent object it waits for; -1 = none
        internal NetworkParentable PrevAwaiting, NextAwaiting;
        // Caches, kept out of the editor's domain-reload serialization: it would turn a null one on a loaded prefab into a
        // fake null that passes an is-null check.
        [NonSerialized] private Transform _home;
        [NonSerialized] private Transform _transform;
        [NonSerialized] private bool      _homeKnown, _onObject;

        private protected Transform CachedTransform
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _transform is null ? _transform = transform : _transform;
        }

        private static readonly List<NetworkBehaviour> _onTarget = new();

        internal bool WantsParent => _syncParent == ParentSync.On || (_syncParent == ParentSync.Auto && TryGetComponent(out NetworkObject _));

        internal Transform Home => _home;

        internal void NoteHome()
        {
            _onObject = TryGetComponent(out NetworkObject _);
            if (_homeKnown)
                return;
            _homeKnown = true;
            _home      = CachedTransform.parent;
        }

        internal void ResetParent()
        {
            Parent      = null;
            Shown       = default;
            ParentFound = true;
            ParentDue   = Tick.Invalid;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal unsafe ParentEntry StateEntry()
        {
            uint* p = (uint*)Object.CachedStatePtr;
            return p == null ? Shown : ParentEntry.Read(p + EntryWord);
        }

        internal bool PoseInScene(in ParentEntry e) => e.IsHome && _onObject;

        internal unsafe Transform PoseParentOn(InterpolationSource source, int* toEntity)
        {
            if (source == InterpolationSource.Auto || EntryWord < 0)
                return PoseParent;
            ParentEntry e = toEntity != null ? ParentEntry.Read((uint*)toEntity + EntryWord) : StateEntry();
            if (e.SamePlace(Shown))
                return PoseParent;
            if (PoseInScene(e))
                return null;
            return Sandbox.Sim.ResolveParent(e, out _, out Transform target) && target != null ? target : _home;
        }

        /// <summary>While this copy is drawn behind a parent change: true, with the transform a pose read
        /// from the newest state is relative to (null for the scene). <c>transform.parent</c> is still the
        /// one its drawing shows, so place such a pose in this one's space.</summary>
        protected bool TrailsStateParent(out Transform statePoseParent)
        {
            statePoseParent = null;
            if (!ParentDue.IsValid)
                return false;
            ParentEntry state = StateEntry();
            if (state.SamePlace(Shown))
                return false;
            if (!PoseInScene(state))
                statePoseParent = Sandbox.Sim.ResolveParent(state, out _, out Transform target) && target != null ? target : _home;
            return true;
        }

        internal void PlaceUnder(NetworkObject parent, Transform target, in ParentEntry entry, bool found, bool stays)
        {
            Shown       = entry;
            ParentFound = found;
            Parent      = entry.IsHome ? null : parent;
            ApplyAgain();
            Transform to = target != null ? target : _home;
            if (transform.parent == to)
                return;
            transform.SetParent(to, stays);
            if (to == null)
                Sandbox.PlaceInSandbox(gameObject);
        }

        /// <summary>Back home on this peer alone, as the object it was under leaves. What was shown is kept,
        /// so a state that still names that object is looked for again rather than taken as arrived.</summary>
        internal void GoHome()
        {
            Parent      = null;
            ParentFound = Shown.IsHome;
            if (transform.parent == _home)
                return;
            transform.SetParent(_home, true);
            if (_home == null && Sandbox != null)
                Sandbox.PlaceInSandbox(gameObject);
        }

        // The pose is now in another transform's space: it jumps, so every peer snaps instead of gliding.
        private unsafe void CountJump()
        {
            int  w = TeleportWord;
            int* s = w >= 0 ? StateBasePtr : null;
            if (s != null)
                s[w]++;
        }

        private ParentEntry TargetOf(Transform parent, bool stays, out NetworkObject holder)
        {
            int target = 0;
            if (!parent.TryGetComponent(out holder))
            {
                parent.GetComponents(_onTarget);
                for (int i = 0; i < _onTarget.Count && holder == null; i++)
                    if (_onTarget[i].Object != null)
                    {
                        holder = _onTarget[i].Object;
                        target = _onTarget[i].BehaviourId + 1;
                    }

                _onTarget.Clear();
            }

            if (holder == null)
                throw new ArgumentException($"'{parent.name}' is neither the root of a spawned object nor holds a network behaviour " +
                                            "(a NetworkParentable with Sync Parent off will do).", nameof(parent));
            if (holder.Sandbox != Sandbox || !holder.IsValid || holder.Id < 0)
                throw new ArgumentException($"'{holder.name}' is not spawned in this sandbox.", nameof(parent));
            if (holder.IsPredictedSpawn)
                throw new ArgumentException($"'{holder.name}' is a predicted spawn the server has not confirmed.", nameof(parent));
            if (parent == transform || parent.IsChildOf(transform))
                throw new ArgumentException($"'{parent.name}' is '{name}' or below it.", nameof(parent));
            return ParentEntry.Of(holder, target, stays);
        }
    }
}
