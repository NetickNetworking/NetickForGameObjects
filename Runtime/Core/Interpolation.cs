using System;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    /// <summary>How a property's words are interpolated: the component count and the arithmetic (componentwise lerp, a rotation
    /// blend, the short way round an angle).</summary>
    public enum InterpKind : byte
    {
        Float      = 0,   // 1 word
        Vector2    = 1,   // 2
        Vector3    = 2,   // 3
        Vector4    = 3,   // 4 — also Color (r,g,b,a)
        Quaternion = 4,   // 4, blended as a rotation (shortest arc, renormalized)
        Angle      = 5,   // 1, DEGREES, lerped the short way round the circle
        Discrete   = 6,   // 1 — whole numbers, enums, bool, NetworkBool: nothing between two values, so the nearer record's
        Double     = 7,   // 2
    }

    /// <summary>Which timeline a property is interpolated on. Values match the core's
    /// NetickInterpSource so a draw casts straight across.</summary>
    public enum InterpolationSource
    {
        /// <summary>Owned or predicted → Local, proxy → Remote. The core routes it;
        /// the right answer for almost everything, and it makes one accessor correct on host and client alike.</summary>
        Auto   = 0,
        /// <summary>This peer's own timeline: previous tick → live, at the simulation clock's
        /// sub-tick fraction. For what we author or predict.</summary>
        Local  = 1,
        /// <summary>The received states, drawn behind the newest to absorb jitter. For a
        /// property only a remote peer writes, even on an object we predict.</summary>
        Remote = 2,
    }

    internal static class InterpKindInfo
    {
        public static int Words(InterpKind kind) => kind switch
        {
            InterpKind.Float => 1,
            InterpKind.Angle => 1,
            InterpKind.Discrete => 1,
            InterpKind.Vector2 => 2,
            InterpKind.Double => 2,
            InterpKind.Vector3 => 3,
            _ => 4,
        };
    }

    /// <summary>One interpolated property in a behaviour's table. Offsets are LOCAL: LocalWord into
    /// the behaviour's state slice (or its input-owner-only slice), RenderFloat into its render block —
    /// so the same static table serves every instance whatever its slice offset. Woven from
    /// <see cref="Smooth"/>.</summary>
    public readonly struct SmoothEntry
    {
        /// <summary>First state word of the property, within the behaviour's slice.</summary>
        public readonly int                 LocalWord;
        /// <summary>The behaviour's slice LocalWord indexes, the one for the property's relevancy.</summary>
        public readonly Relevancy           Relevancy;
        /// <summary>First result float, within the behaviour's render block.</summary>
        public readonly int                 RenderFloat;
        public readonly InterpKind          Kind;
        public readonly InterpolationSource Source;
        /// <summary>round(1 / precision) for a quantized property — a source word holds
        /// value*Q (see Quantization). 0 = the word is raw float bits.</summary>
        public readonly int                 Q;
        /// <summary>Whether prediction error is glided away rather than snapped. This, not
        /// <see cref="Decay"/>, is what turns correction on — so a rate of 0 can mean "use the
        /// default" instead of "off".</summary>
        public readonly bool                Correct;
        /// <summary>Error decay rate, 1/seconds. 0 = the default.</summary>
        public readonly float               Decay;
        /// <summary>Error magnitude past which the correction is dropped instead of glided away — an
        /// un-signalled teleport should snap. Metres for a position, RADIANS for a rotation.
        /// 0 = the default for this kind.</summary>
        public readonly float               TeleportThreshold;

        /// <summary>The property's name. The ONLY stable handle a caller has on an entry: everything
        /// else here is a weaver-assigned offset, and the weaver runs after the compiler, so it can
        /// neither hand out a generated accessor nor promise an offset that survives a base class
        /// gaining a [Smooth] property. Used by NetworkBehaviour's name-keyed lookups.</summary>
        public readonly string Name;

        /// <summary>A Vector3 whose step between two records, at least the behaviour's snap distance, makes
        /// the whole behaviour snap instead of interpolating (an un-signalled teleport).</summary>
        public readonly bool Snaps;

        /// <summary>False: on its state owner the property renders its current value, not the interpolation
        /// between the last two ticks.</summary>
        public readonly bool InterpolateStateOwner;

        public SmoothEntry(
            int                 localWord,
            int                 renderFloat,
            InterpKind          kind,
            InterpolationSource source                = InterpolationSource.Auto,
            int                 q                     = 0,
            bool                correct               = false,
            float               decay                 = 0f,
            float               teleportThreshold     = 0f,
            string              name                  = null,
            Relevancy           relevancy             = Relevancy.Everyone,
            bool                snaps                 = false,
            bool                interpolateStateOwner = true)
        {
            LocalWord             = localWord;
            RenderFloat           = renderFloat;
            Kind                  = kind;
            Source                = source;
            Q                     = q;
            Correct               = correct;
            Decay                 = decay;
            TeleportThreshold     = teleportThreshold;
            Name                  = name;
            Relevancy             = relevancy;
            Snaps                 = snaps;
            InterpolateStateOwner = interpolateStateOwner;
        }
    }

    /// <summary>The interpolation state of one property, typed. Get it from
    /// <c>NetworkBehaviour.TryGetInterpolator&lt;T&gt;(nameof(MyProperty), out var it)</c>.</summary>
    public unsafe readonly struct Interpolator<T> where T : unmanaged
    {
        private readonly int*       _from, _to;
        private readonly float[]    _block;
        private readonly int        _value, _error;
        private readonly float      _alpha;
        private readonly int        _q;
        private readonly InterpKind _kind;

        internal Interpolator(int* from, int* to, float alpha, int q, InterpKind kind, float[] block, int value, int error)
        {
            _from  = from;
            _to    = to;
            _alpha = alpha;
            _q     = q;
            _kind  = kind;
            _block = block;
            _value = value;
            _error = error;
        }

        /// <summary>The older bracketing sample, dequantized.</summary>
        public T     From  => ReadWords(_from);
        /// <summary>The newer bracketing sample, dequantized. Both collapse onto the same record
        /// when nothing is arriving — then <see cref="Alpha"/> is irrelevant and From == To.</summary>
        public T     To    => ReadWords(_to);
        /// <summary>Fraction between From and To, [0,1].</summary>
        public float Alpha => _alpha;
        /// <summary>The un-decayed prediction error still being corrected away (zero on a state owner,
        /// and whenever error correction is off).</summary>
        public T     Error => ReadSlot(_error);
        /// <summary>What is drawn this frame: interpolated, dequantized, corrected. The same value the generated <c>XRender</c>
        /// accessor returns.</summary>
        public T     Value => ReadSlot(_value);

        private T ReadWords(int* w)
        {
            if (w == null)
                return default;
            if (_q == 0)
                return *(T*)w;
            T r = default;
            SmoothMath.Dequantize(_kind, w, _q, (float*)&r, InterpKindInfo.Words(_kind));
            return r;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T ReadSlot(int at)
        {
            if (_block == null)
                return default;
            fixed (float* p = &_block[at])
                return *(T*)p;
        }
    }

    internal enum Handover : byte
    {
        None,
        Seed,
        /// <summary>A former state owner has no received states of the object until the new state owner's
        /// reach the play head. Until then it holds what it drew; then it glides onto the interpolation.</summary>
        AwaitBracket,
    }

    internal struct SmoothSettings
    {
        public InterpolationSource Source;
        public float               Decay, Threshold, SnapDistance;

        public static unsafe bool Stepped(int* from, int* to, int q, float distance)
        {
            if (distance <= 0f || from == to)
                return false;
            UnityEngine.Vector3 a = q == 0 ? *(UnityEngine.Vector3*)from : UnityQuantization.ReadVector3(from, q);
            UnityEngine.Vector3 b = q == 0 ? *(UnityEngine.Vector3*)to : UnityQuantization.ReadVector3(to, q);
            return (b - a).sqrMagnitude >= distance * distance;
        }
    }

    internal static unsafe class SmoothMath
    {
        // Results are render values, never state or the wire: dequantizing multiplies by a reciprocal, and float sums are fine.

        public static void Draw(InterpKind kind, int* from, int* to, float alpha, int q, float* result, float* error, float decay, float teleport, float dt)
        {
            switch (kind)
            {
                case InterpKind.Quaternion:
                    Rotation(from, to, alpha, q, result);
                    break;
                case InterpKind.Angle:
                    // The DELTA wraps, which picks the short way round: the stored words need not sit in any range.
                    float a = Read1(from, q);
                    *result = a + WrapDegrees(Read1(to, q) - a) * alpha;
                    break;
                case InterpKind.Discrete:
                    *(int*)result = *(alpha < 0.5f ? from : to);
                    return;
                case InterpKind.Double:
                    double d = ReadDouble(from);
                    WriteDouble(result, d + (ReadDouble(to) - d) * alpha);
                    break;
                default:
                    Linear(from, to, alpha, q, result, InterpKindInfo.Words(kind));
                    break;
            }

            if (decay > 0f && Decay(kind, error, decay, teleport, dt))
                AddError(kind, result, error);
            if (kind == InterpKind.Angle)
                *result = WrapDegrees(*result);
        }

        public static bool Decay(InterpKind kind, float* error, float decay, float teleport, float dt)
        {
            switch (kind)
            {
                case InterpKind.Quaternion:
                    return DecayRotation(error, decay, teleport, dt);
                case InterpKind.Discrete:
                    return false;
                case InterpKind.Angle:
                    float e = WrapDegrees(*error) * Keep(decay, dt);
                    if (teleport > 0f && MathF.Abs(e) > teleport || MathF.Abs(e) < NegligibleDegrees)
                        e = 0f;
                    *error = e;
                    return e != 0f;
                case InterpKind.Double:
                    double de = ReadDouble(error) * Keep(decay, dt);
                    if (teleport > 0f && Math.Abs(de) > teleport || Math.Abs(de) < Negligible)
                        de = 0.0;
                    WriteDouble(error, de);
                    return de != 0.0;
                default:
                    int n = InterpKindInfo.Words(kind);
                    float keep = Keep(decay, dt), sq = 0f;
                    for (int c = 0; c < n; c++)
                    {
                        error[c] *= keep;
                        sq       += error[c] * error[c];
                    }

                    if (!(teleport > 0f && sq > teleport * teleport) && sq >= Negligible * Negligible)
                        return true;
                    for (int c = 0; c < n; c++)
                        error[c] = 0f;
                    return false;
            }
        }

        /// <summary>Dequantize <paramref name="n"/> source words into floats, as a draw reads them, so the error capture reads live
        /// state the same way.</summary>
        public static void Dequantize(InterpKind kind, int* words, int q, float* dst, int n)
        {
            if (kind == InterpKind.Quaternion && q != 0)
                Quantization.ReadRotation(words, q, dst);
            else if (q == 0)
                for (int i = 0; i < n; i++)
                    dst[i] = ((float*)words)[i];
            else
            {
                float scale = 1f / q;
                for (int i = 0; i < n; i++)
                    dst[i] = words[i] * scale;
            }
        }

        /// <summary>Fold one frame's misprediction into the standing error: <c>error += pre - post</c>, both the state at the SAME tick,
        /// before and after rebasing on newer authority, so the difference holds no legitimate motion. A new error stacks on what has
        /// not decayed yet.
        /// <para>Rotations compose instead (<c>error = conj(post)*pre * error</c>), and an all-zero slot reads as IDENTITY, so a zeroed
        /// render block means "no error" for rotations too.</para></summary>
        public static void AccumulateError(InterpKind kind, float* pre, float* post, float* error)
        {
            switch (kind)
            {
                case InterpKind.Angle:
                    // Wrapped, so a misprediction across the seam is one degree, not 359, and the total never winds past a turn.
                    *error = WrapDegrees(*error + WrapDegrees(*pre - *post));
                    return;
                case InterpKind.Double:
                    WriteDouble(error, ReadDouble(error) + ReadDouble(pre) - ReadDouble(post));
                    return;
                case InterpKind.Quaternion:
                    float* p = stackalloc float[12];
                    float* d = p + 4, r = p + 8;
                    (p[0], p[1], p[2], p[3]) = (-post[0], -post[1], -post[2], post[3]);
                    Mul(p, pre, d);
                    if (IsZero4(error))
                        Normalize4(d, error);
                    else
                    {
                        Mul(d, error, r);
                        Normalize4(r, error);
                    }

                    return;
                default:
                    for (int i = 0, n = InterpKindInfo.Words(kind); i < n; i++)
                        error[i] += pre[i] - post[i];
                    return;
            }
        }

        /// <summary>An error's size in its kind's units, the ones a teleport threshold is in: metres, radians for a rotation, degrees
        /// for an angle.</summary>
        public static float ErrorSize(InterpKind kind, float* error)
        {
            switch (kind)
            {
                case InterpKind.Quaternion:
                    return IsZero4(error) ? 0f : Angle(error[3]);
                case InterpKind.Angle:
                    return MathF.Abs(WrapDegrees(*error));
                case InterpKind.Double:
                    return (float)Math.Abs(ReadDouble(error));
                default:
                    float sq = 0f;
                    for (int i = 0, n = InterpKindInfo.Words(kind); i < n; i++)
                        sq += error[i] * error[i];
                    return MathF.Sqrt(sq);
            }
        }

        private static void Linear(int* from, int* to, float alpha, int q, float* result, int n)
        {
            if (q == 0)
                for (int c = 0; c < n; c++)
                {
                    float a = ((float*)from)[c];
                    result[c] = a + (((float*)to)[c] - a) * alpha;
                }
            else
            {
                float scale = 1f / q;
                for (int c = 0; c < n; c++)
                {
                    float a = from[c] * scale;
                    result[c] = a + (to[c] * scale - a) * alpha;
                }
            }
        }

        // Shortest arc (the far record negated on a negative dot), renormalized: dequantized components are never unit.
        private static void Rotation(int* from, int* to, float alpha, int q, float* result)
        {
            float* a = stackalloc float[8];
            float* b = a + 4;
            ReadRotation(from, q, a);
            ReadRotation(to, q, b);
            float s = a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3] < 0f ? -1f : 1f;
            for (int c = 0; c < 4; c++)
                b[c] = a[c] + (s * b[c] - a[c]) * alpha;
            Normalize4(b, result);
        }

        // Slerp toward identity rather than scaling components: a rotation error has no "times 0.9". All zero is the identity.
        private static bool DecayRotation(float* e, float decay, float teleport, float dt)
        {
            if (IsZero4(e))
                return false;
            float k = 1f - Keep(decay, dt), w = e[3] < 0f ? -1f : 1f;
            e[0] *= 1f - k;
            e[1] *= 1f - k;
            e[2] *= 1f - k;
            e[3] += (w - e[3]) * k;
            Normalize4(e, e);
            float angle = Angle(e[3]);
            if (!(teleport > 0f && angle > teleport) && angle >= NegligibleAngle)
                return true;
            e[0] = e[1] = e[2] = e[3] = 0f;
            return false;
        }

        private static void AddError(InterpKind kind, float* result, float* error)
        {
            switch (kind)
            {
                case InterpKind.Quaternion:
                    float* r = stackalloc float[4];
                    Mul(result, error, r);
                    Normalize4(r, result);
                    return;
                case InterpKind.Double:
                    WriteDouble(result, ReadDouble(result) + ReadDouble(error));
                    return;
                default:
                    for (int c = 0, n = InterpKindInfo.Words(kind); c < n; c++)
                        result[c] += error[c];
                    return;
            }
        }

        // Flush invisible residuals, or asymptotic decay would keep objects drawing. A rotation's is an angle: its w is nonlinear.
        private const float Negligible        = 1e-4f;                             // units (0.1mm at 1 unit = 1m)
        private const float NegligibleAngle   = 1e-3f;                             // radians (~0.06 degrees)
        private const float NegligibleDegrees = NegligibleAngle * 180f / 3.14159265f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Keep(float decay, float dt) => decay > 0f ? MathF.Exp(-decay * dt) : 0f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float WrapDegrees(float deg) => deg - 360f * MathF.Floor(deg / 360f + 0.5f);

        // A rotation's size in radians, from its w: |w| because q and -q are the same rotation.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Angle(float w) => 2f * MathF.Acos(MathF.Min(1f, MathF.Abs(w)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Read1(int* w, int q) => q == 0 ? *(float*)w : *w * (1f / q);

        // Two words, since a property offset is only 4-byte aligned.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double ReadDouble(void* p)
        {
            ulong bits = ((uint*)p)[0] | (ulong)((uint*)p)[1] << 32;
            return *(double*)&bits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteDouble(void* p, double v)
        {
            ulong bits = *(ulong*)&v;
            ((uint*)p)[0] = (uint)bits;
            ((uint*)p)[1] = (uint)(bits >> 32);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsZero4(float* p) => p[0] == 0f && p[1] == 0f && p[2] == 0f && p[3] == 0f;

        // r = a * b, the Hamilton product. r is neither a nor b.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Mul(float* a, float* b, float* r)
        {
            r[0] = a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1];
            r[1] = a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0];
            r[2] = a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3];
            r[3] = a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Normalize4(float* v, float* into)
        {
            float sq = v[0] * v[0] + v[1] * v[1] + v[2] * v[2] + v[3] * v[3];
            if (!(sq > 1e-12f))
            {
                (into[0], into[1], into[2], into[3]) = (0f, 0f, 0f, 1f);
                return;
            }

            float k = 1f / MathF.Sqrt(sq);
            for (int c = 0; c < 4; c++)
                into[c] = v[c] * k;
        }

        private static void ReadRotation(int* w, int q, float* r)
        {
            if (q == 0)
            {
                for (int c = 0; c < 4; c++)
                    r[c] = ((float*)w)[c];
                return;
            }

            float scale = 1f / q;
            for (int c = 0; c < 3; c++)
                r[c] = w[c] * scale;
            int drop = w[3] - 1;
            if ((uint)drop > 3u)
            {
                (r[0], r[1], r[2], r[3]) = (0f, 0f, 0f, 1f);
                return;
            }

            r[3] = MathF.Sqrt(MathF.Max(0f, 1f - (r[0] * r[0] + r[1] * r[1] + r[2] * r[2])));
            if (drop < 3)
                (r[3], r[drop]) = (r[drop], r[3]);
        }
    }
}
