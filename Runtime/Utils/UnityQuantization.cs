using System.ComponentModel;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary><see cref="Quantization"/> for Unity's types, called by generated [Networked] accessors and the
    /// built-in components. Each Unity type is reinterpreted as the float container of the same layout, so nothing is
    /// copied.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static unsafe class UnityQuantization
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Encode(float value, int q) => Quantization.Encode(value, q);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Decode(int word, int q) => Quantization.Decode(word, q);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteVector2(int* p, Vector2 v, int q) => Quantization.WriteFloat2(p, *(Float2*)&v, q);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector2 ReadVector2(int* p, int q)
        {
            Float2 f = Quantization.ReadFloat2(p, q);
            return *(Vector2*)&f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteVector3(int* p, Vector3 v, int q) => Quantization.WriteFloat3(p, *(Float3*)&v, q);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector3 ReadVector3(int* p, int q)
        {
            Float3 f = Quantization.ReadFloat3(p, q);
            return *(Vector3*)&f;
        }

        // A quantized quaternion is a rotation: it reads back unit length, and as either q or -q.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteQuaternion(int* p, Quaternion v, int q) => Quantization.WriteRotation(p, *(Float4*)&v, q);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Quaternion ReadQuaternion(int* p, int q)
        {
            Float4 f = Quantization.ReadRotation(p, q);
            return *(Quaternion*)&f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteColor(int* p, Color v, int q) => Quantization.WriteFloat4(p, *(Float4*)&v, q);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Color ReadColor(int* p, int q)
        {
            Float4 f = Quantization.ReadFloat4(p, q);
            return *(Color*)&f;
        }

        // An Angle's word holds its wrapped degrees, quantized like a float.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteAngle(int* p, Angle v, int q) => p[0] = Quantization.Encode(v.Value, q);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Angle ReadAngle(int* p, int q) => new Angle(Quantization.Decode(p[0], q));
    }
}
