using System.Runtime.CompilerServices;

namespace Netick
{
    internal static unsafe class Fnv1a
    {
        // A result that places replicated state or names a stream must never change, so neither may these.

        public const uint   Basis32 = 2166136261u;
        public const ulong  Basis64 = 14695981039346656037UL;
        private const uint  Prime32 = 16777619u;
        private const ulong Prime64 = 1099511628211UL;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Hash32(byte* p, int length, uint h = Basis32)
        {
            for (int i = 0; i < length; i++)
                h = (h ^ p[i]) * Prime32;
            return h;
        }

        public static uint Hash32(string s, uint h = Basis32)
        {
            foreach (char c in s)
                h = (h ^ c) * Prime32;
            return h;
        }

        public static ulong Hash64(string s, ulong h = Basis64)
        {
            foreach (char c in s)
                h = (h ^ c) * Prime64;
            return h;
        }

        public static ulong Hash64(ulong v, ulong h = Basis64)
        {
            for (int i = 0; i < 8; i++, v >>= 8)
                h = (h ^ (v & 0xFF)) * Prime64;
            return h;
        }
    }
}
