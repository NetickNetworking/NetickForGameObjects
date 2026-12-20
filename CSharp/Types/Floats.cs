using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Netick
{
    /// <summary>Two consecutive floats, for engine-neutral APIs such as <see cref="Quantization"/>: an integration
    /// fills one from its own vector type. It carries no math.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Float2
    {
        public float X, Y;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Float2(float x, float y)
        {
            X = x;
            Y = y;
        }

        public override string ToString() => $"({X}, {Y})";
    }

    /// <summary>Three consecutive floats, for engine-neutral APIs such as <see cref="Quantization"/>: an integration
    /// fills one from its own vector type. It carries no math.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Float3
    {
        public float X, Y, Z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Float3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public override string ToString() => $"({X}, {Y}, {Z})";
    }

    /// <summary>Four consecutive floats, for engine-neutral APIs such as <see cref="Quantization"/>: a vector, a
    /// rotation (x, y, z, w) or a colour (r, g, b, a), filled from an integration's own type. It carries no
    /// math.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Float4
    {
        public float X, Y, Z, W;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Float4(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public override string ToString() => $"({X}, {Y}, {Z}, {W})";
    }
}
