using System;
using System.Runtime.CompilerServices;
#if UNITY_5_3_OR_NEWER
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
#else
using System.Runtime.InteropServices;
#endif

namespace Netick
{
    /// <summary>Native memory, which the garbage collector never sees: the allocator Netick uses itself, Unity's in
    /// Unity builds so its profiler sees the memory, and the process heap elsewhere. Free each block from
    /// <see cref="Malloc"/> or <see cref="Realloc"/> with <see cref="Free"/>.</summary>
    public static unsafe class MemoryAllocation
    {
        // The allocator is chosen at compile time, one per build, so a block is always freed by the allocator that made
        // it.

        private const int Alignment = 16;

        /// <summary>An uninitialised block. Throws when the memory cannot be had.</summary>
        public static void* Malloc(long bytes)
        {
#if UNITY_5_3_OR_NEWER
            void* block = UnsafeUtility.Malloc(bytes, Alignment, Allocator.Persistent);
            if (block == null && bytes > 0)
                throw new OutOfMemoryException($"Netick could not allocate {bytes} bytes.");
            return block;
#else
            return (void*)Marshal.AllocHGlobal((IntPtr)bytes);
#endif
        }

        /// <summary>Free a block from <see cref="Malloc"/> or <see cref="Realloc"/>. Null is ignored.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Free(void* block)
        {
            if (block == null)
                return;
#if UNITY_5_3_OR_NEWER
            UnsafeUtility.Free(block, Allocator.Persistent);
#else
            Marshal.FreeHGlobal((IntPtr)block);
#endif
        }

        /// <summary>A new block of <paramref name="bytes"/> holding the first <paramref name="usedBytes"/> of
        /// <paramref name="block"/>, which is freed. A null block is a plain allocation.</summary>
        public static void* Realloc(void* block, long usedBytes, long bytes)
        {
            void* grown = Malloc(bytes);
            if (block != null)
            {
                Copy(grown, block, Math.Min(usedBytes, bytes));
                Free(block);
            }

            return grown;
        }

        /// <summary>Copy between blocks that do not overlap.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Copy(void* to, void* from, long bytes)
        {
#if UNITY_5_3_OR_NEWER
            UnsafeUtility.MemCpy(to, from, bytes);
#else
            Buffer.MemoryCopy(from, to, bytes, bytes);
#endif
        }

        /// <summary>Copy within one block, where the ranges may overlap.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Move(void* to, void* from, long bytes)
        {
#if UNITY_5_3_OR_NEWER
            UnsafeUtility.MemMove(to, from, bytes);
#else
            Buffer.MemoryCopy(from, to, bytes, bytes);
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Clear(void* block, long bytes)
        {
#if UNITY_5_3_OR_NEWER
            UnsafeUtility.MemClear(block, bytes);
#else
            new Span<byte>(block, checked((int)bytes)).Clear();
#endif
        }

        // Above this many words a compare goes native (vectorised there; Unity's Mono JIT does not
        // auto-vectorise). Below it the P/Invoke costs more than the compare.
        private const int NativeCompareWords = 8;

        internal static int FirstDifference(byte* a, byte* b, int bytes) => NetickNative.CompareBytes(a, b, bytes);

        internal static bool Differs(int* a, int* b, int words)
        {
            if (words > NativeCompareWords)
                return FirstDifference((byte*)a, (byte*)b, words * 4) >= 0;
            for (int i = 0; i < words; i++)
                if (a[i] != b[i])
                    return true;
            return false;
        }

        /// <summary>True when the two ranges hold the same bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Equal(void* a, void* b, long bytes)
        {
#if UNITY_5_3_OR_NEWER
            return UnsafeUtility.MemCmp(a, b, bytes) == 0;
#else
            int n = checked((int)bytes);
            return new ReadOnlySpan<byte>(a, n).SequenceEqual(new ReadOnlySpan<byte>(b, n));
#endif
        }
    }
}
