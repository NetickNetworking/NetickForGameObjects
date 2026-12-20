using System;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    /// <summary>Where an object's state sits in this peer's world state: the block to copy with
    /// <see cref="NetworkSandbox.CopyWorldStateTo(int, Span{byte})"/> and the byte offset in it. From
    /// <see cref="NetworkObject.GetStateRef"/>; it holds on this peer for the object's life.</summary>
    public struct EntityStateRef
    {
        public int  StateSizeBytes;
        public long StateOffsetBytes;
        public int  BlockIndex;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public EntityStateRef(int stateSizeBytes, long stateOffsetBytes, int blockIndex)
            => (StateSizeBytes, StateOffsetBytes, BlockIndex) = (stateSizeBytes, stateOffsetBytes, blockIndex);
    }

    /// <summary>Where a behaviour's state sits in this peer's world state; see <see cref="EntityStateRef"/>. From
    /// <see cref="NetworkBehaviour.GetStateRef"/>.</summary>
    public struct BehaviourStateRef
    {
        public int  StateSizeBytes;
        public long StateOffsetBytes;
        public int  BlockIndex;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public BehaviourStateRef(int stateSizeBytes, long stateOffsetBytes, int blockIndex)
            => (StateSizeBytes, StateOffsetBytes, BlockIndex) = (stateSizeBytes, stateOffsetBytes, blockIndex);
    }
}
