using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>The base of everything the network loop runs. A NetickBehaviour has no networked state of its own: it
    /// is game logic that wants the network's ticks. <see cref="NetworkBehaviour"/> adds state, input and RPCs.
    ///
    /// <para>It runs in one of two ways. On a NetworkObject it follows that object: it starts and stops with it, and
    /// ticks when the object is simulated. On its own, in a sandbox's scene or attached with
    /// <see cref="NetworkSandbox.AttachBehaviour"/>, it ticks on every peer while its component is
    /// enabled.</para></summary>
    public abstract class NetickBehaviour : MonoBehaviour
    {
        /// <summary>The instance this behaviour runs in.</summary>
        public NetworkSandbox Sandbox { get; internal set; }

        /// <summary>The object (entity) this behaviour is attached to; null for one that runs on its own.</summary>
        public NetworkObject Object { get; internal set; }

        internal bool Resimulates;

        internal int AttachedIndex = -1;
        internal bool Attached => AttachedIndex >= 0;
        internal int IndexSlot = -1;

        // Its place in each of the sandbox's three execution lists, which check it against the list before trusting it.
        private int _execSlot0 = -1, _execSlot1 = -1, _execSlot2 = -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref int ExecSlot(int list)
        {
            if (list == 0)
                return ref _execSlot0;
            if (list == 1)
                return ref _execSlot1;
            return ref _execSlot2;
        }

        /// <summary>Its object spawned or arrived and is bound, before any <see cref="NetworkStart"/>:
        /// objects that arrive together are all awake before the first of them starts, so one can make
        /// itself findable here for another's NetworkStart. Not called for a behaviour on its own.</summary>
        public virtual void NetworkAwake() { }

        /// <summary>Added to the simulation: its object spawned or arrived, or it was attached. A spawn or an
        /// attach starts at the end of the tick it was made in, or of the next tick when made outside one.</summary>
        public virtual void NetworkStart() { }

        /// <summary>Removed from the simulation. For a behaviour on an object, the complete despawn
        /// wave receives this callback before any object in that wave is unbound or pooled, so final
        /// networked state is readable. A behaviour on its own receives it at the end of the tick it is
        /// detached in, or when its sandbox shuts down; one that Unity destroys simply stops.</summary>
        public virtual void NetworkDestroy() { }

        /// <summary>Fixed network tick. On an object it runs where the object is simulated: on the
        /// state owner (owned objects) and on a predicting client (input-owned objects), where it is
        /// re-run during resimulation, so it MUST be a pure function of (current state,
        /// <see cref="NetworkBehaviour.FetchInput{T}"/> this tick): no wall-clock/Time.deltaTime, no
        /// un-networked side state — else it jitters. On its own it runs once per tick on every peer.</summary>
        public virtual void NetworkFixedUpdate() { }

        /// <summary>Every frame, before the frame's ticks, wherever the behaviour runs. Not part of the
        /// simulation: a predicting client does not run it again.</summary>
        public virtual void NetworkUpdate() { }

        /// <summary>Per-frame render — read interpolated state here.</summary>
        public virtual void NetworkRender() { }

        // The loop callbacks this type overrides, so the loop calls only those. The weaver overrides this
        // for every behaviour type it builds; a type it never saw gets every call.
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public virtual int NetworkCallbacks => Callbacks.All;

        // Its place in every loop callback, from [ExecutionOrder], [ExecuteAfter] and [ExecuteBefore]. The
        // weaver works it out and overrides this for every behaviour type it builds.
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public virtual int NetworkExecutionOrder => 0;
    }

    /// <summary>Bits of <see cref="NetickBehaviour.NetworkCallbacks"/>; the weaver emits the same values.</summary>
    internal static class Callbacks
    {
        public const int FixedUpdate           = 1;
        public const int Update                = 2;
        public const int Render                = 4;
        public const int GameEngineIntoNetcode = 8;
        public const int NetcodeIntoGameEngine = 16;
        public const int All                   = FixedUpdate | Update | Render | GameEngineIntoNetcode | NetcodeIntoGameEngine;
    }
}
