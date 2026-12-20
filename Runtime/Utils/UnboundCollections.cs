using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    internal sealed unsafe class UnboundCollections
    {
        public readonly int* Shared, InputOwnerOnly, StateOwnerOnly;
        public readonly int  SharedBytes, InputOwnerOnlyBytes, StateOwnerOnlyBytes;

        public UnboundCollections(int sharedBytes, int inputOwnerOnlyBytes, int stateOwnerOnlyBytes)
        {
            int shared = (sharedBytes + 3) & ~3, own = (inputOwnerOnlyBytes + 3) & ~3, bytes = shared + own + stateOwnerOnlyBytes;
            Shared              = (int*)MemoryAllocation.Malloc(bytes);
            InputOwnerOnly      = (int*)((byte*)Shared + shared);
            StateOwnerOnly      = (int*)((byte*)InputOwnerOnly + own);
            SharedBytes         = sharedBytes;
            InputOwnerOnlyBytes = inputOwnerOnlyBytes;
            StateOwnerOnlyBytes = stateOwnerOnlyBytes;
            MemoryAllocation.Clear(Shared, bytes);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int* Slice(Relevancy relevancy) => relevancy == Relevancy.StateOwner ? StateOwnerOnly : relevancy == Relevancy.InputOwner ? InputOwnerOnly : Shared;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Bytes(Relevancy relevancy) => relevancy == Relevancy.StateOwner ? StateOwnerOnlyBytes : relevancy == Relevancy.InputOwner ? InputOwnerOnlyBytes : SharedBytes;

        ~UnboundCollections() => MemoryAllocation.Free(Shared);
    }
}
