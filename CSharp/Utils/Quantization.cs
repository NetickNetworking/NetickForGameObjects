using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>Lossy float quantization for replicated state: a value is stored as round(value * q) in one state word
    /// and read back as word / q, so small changes stay small on the wire. Every integration quantizes through here, so
    /// every machine and engine stores the same words.</summary>
    public static unsafe class Quantization
    {
        // Rounds half away from zero (symmetric for +/-), in float only (no double): the one formula, so
        // quantization is identical on every machine.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Encode(float value, int q) => (int)(value * q + (value >= 0f ? 0.5f : -0.5f));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Decode(int word, int q) => word / (float)q;

        /// <summary><paramref name="degrees"/> brought into [0, 360).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float WrapAngle(float degrees)
        {
            if (float.IsNaN(degrees) || float.IsInfinity(degrees))
                return 0f;
            degrees %= 360f;
            if (degrees < 0f)
                degrees += 360f;
            return degrees == 0f || degrees >= 360f ? 0f : degrees;
        }

        /// <summary>Encode an angle in degrees wrapped to [0, 360) at inverse precision <paramref name="q"/>,
        /// folding values that round to 360° back to 0 so the stored word matches the read-back angle.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EncodeAngle(float degrees, int q)
        {
            int word = Encode(WrapAngle(degrees), q);
            return (long)word >= 360L * q ? 0 : word;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteFloat2(int* words, Float2 v, int q)
        {
            words[0] = Encode(v.X, q);
            words[1] = Encode(v.Y, q);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Float2 ReadFloat2(int* words, int q) => new Float2(Decode(words[0], q), Decode(words[1], q));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteFloat3(int* words, Float3 v, int q)
        {
            words[0] = Encode(v.X, q);
            words[1] = Encode(v.Y, q);
            words[2] = Encode(v.Z, q);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Float3 ReadFloat3(int* words, int q) => new Float3(Decode(words[0], q), Decode(words[1], q), Decode(words[2], q));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteFloat4(int* words, Float4 v, int q)
        {
            words[0] = Encode(v.X, q);
            words[1] = Encode(v.Y, q);
            words[2] = Encode(v.Z, q);
            words[3] = Encode(v.W, q);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Float4 ReadFloat4(int* words, int q)
            => new Float4(Decode(words[0], q), Decode(words[1], q), Decode(words[2], q), Decode(words[3], q));

        private const float Keep = 0.6f;   // the left-out component stays put until it falls below this

        /// <summary>Store a rotation (x, y, z, w) of any length in four words: three components as
        /// round(value * q) and, last, one plus the index of the component left out (0 = nothing stored).
        /// That component is positive (q and -q are one rotation) and follows from the other three, so a
        /// turning object changes one word fewer per tick and a sign flip in the source changes none. x, y
        /// and z keep their own words; w takes the word of whichever of them is left out. The words'
        /// previous contents choose which component is left out, so write over the last value.</summary>
        public static void WriteRotation(int* words, Float4 rotation, int q)
        {
            double x = rotation.X, y = rotation.Y, z = rotation.Z, w = rotation.W;
            double lengthSq = x * x + y * y + z * z + w * w;
            if (!(lengthSq > 1e-12) || double.IsInfinity(lengthSq))
            {
                words[0] = words[1] = words[2] = words[3] = 0;   // no orientation: reads back as the zero rotation
                return;
            }

            double inv = 1.0 / Math.Sqrt(lengthSq);
            float* c   = stackalloc float[4];
            c[0] = (float)(x * inv);
            c[1] = (float)(y * inv);
            c[2] = (float)(z * inv);
            c[3] = (float)(w * inv);

            int drop = words[3] - 1;
            if ((uint)drop > 3u || Math.Abs(c[drop]) < Keep)
            {
                drop = 0;
                for (int i = 1; i < 4; i++)
                    if (Math.Abs(c[i]) > Math.Abs(c[drop]))
                        drop = i;
            }

            float sign = c[drop] < 0f ? -1f : 1f;
            for (int i = 0; i < 3; i++)
                words[i] = Encode((i == drop ? c[3] : c[i]) * sign, q);
            words[3] = drop + 1;
        }

        /// <summary>A rotation stored by <see cref="WriteRotation"/>: unit length, as either q or -q. The
        /// left-out component comes from integer sums and one square root, so every machine reads the same.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Float4 ReadRotation(int* words, int q)
        {
            Float4 r;
            ReadRotation(words, q, (float*)&r);
            return r;
        }

        /// <summary><see cref="ReadRotation(int*, int)"/> into four floats (x, y, z, w).</summary>
        public static void ReadRotation(int* words, int q, float* xyzw)
        {
            float fq   = q;
            int   drop = words[3] - 1;
            xyzw[0] = words[0] / fq;
            xyzw[1] = words[1] / fq;
            xyzw[2] = words[2] / fq;
            xyzw[3] = 0f;
            if ((uint)drop > 3u)
                return;
            ulong q2   = q > 0 ? (ulong)(long)q * (ulong)(long)q : 0ul;
            ulong w0   = (ulong)Math.Abs((long)words[0]);
            ulong w1   = (ulong)Math.Abs((long)words[1]);
            ulong w2   = (ulong)Math.Abs((long)words[2]);
            ulong sum  = w0 * w0 + w1 * w1 + w2 * w2;
            float left = sum < q2 ? (float)(Math.Sqrt(q2 - sum) / q) : 0f;
            if (drop < 3)
                xyzw[3] = xyzw[drop];
            xyzw[drop] = left;
        }
    }
}
