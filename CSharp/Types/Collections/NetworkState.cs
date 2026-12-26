using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>How a collection view encodes a float-based element or key into state words when quantized.</summary>
    public enum QuantizedFormat : byte
    {
        /// <summary>Raw bytes (no quantization).</summary>
        None     = 0,
        /// <summary>One float encoded as round(value * q).</summary>
        Float1   = 1,
        /// <summary>Two consecutive floats (such as Vector2 or Float2).</summary>
        Float2   = 2,
        /// <summary>Three consecutive floats (such as Vector3 or Float3).</summary>
        Float3   = 3,
        /// <summary>Four consecutive floats (such as Color, Vector4 or Float4).</summary>
        Float4   = 4,
        /// <summary>A rotation quaternion (x, y, z, w) stored as smallest-three plus the dropped component index.</summary>
        Rotation = 5,
        /// <summary>An angle in degrees wrapped to [0, 360) and encoded as round(degrees * q).</summary>
        Angle    = 6,
    }

    /// <summary>How a collection view lays out its words, for a tool that must reserve state for one
    /// without running it: <c>HeaderWords + capacity * (EntryWords + the words of each type argument)</c>,
    /// where a type argument takes its size rounded up to whole words.</summary>
    [AttributeUsage(AttributeTargets.Struct)]
    public sealed class NetworkCollectionAttribute : Attribute
    {
        public readonly int HeaderWords, EntryWords;

        public NetworkCollectionAttribute(int headerWords, int entryWords)
        {
            HeaderWords = headerWords;
            EntryWords  = entryWords;
        }
    }

    internal static unsafe class NetworkState
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int* Bind(NetickWorld world, NetickEntityId entity, int byteOffset, long bytes, ref bool readOnly)
        {
            if (byteOffset < 0 || (byteOffset & 3) != 0)
                throw new ArgumentOutOfRangeException(nameof(byteOffset));
            byte* p = (byte*)world.StatePtr(entity);
            if (p != null && byteOffset + bytes > world.StateBytes(entity))
                throw new ArgumentOutOfRangeException("capacity", "The collection extends past the state of its entity.");
            return p == null ? null : (int*)(p + byteOffset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Bytes(long words)
        {
            if (words < 0 || words > int.MaxValue / 4)
                throw new ArgumentOutOfRangeException("capacity");
            return (int)words * 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Writable(bool readOnly)
        {
            if (readOnly)
                Refuse();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Refuse() => throw new InvalidOperationException("This view is read-only.");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Full(string collection) => throw new InvalidOperationException($"{collection} is full.");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Empty(string collection) => throw new InvalidOperationException($"{collection} is empty.");
    }

    internal static unsafe class ElementCodec
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static QuantizedFormat Validate<T>(int inversePrecision, QuantizedFormat format) where T : unmanaged
        {
            if (inversePrecision <= 0 || format == QuantizedFormat.None)
                return QuantizedFormat.None;
            int expected = format switch
            {
                QuantizedFormat.Float1 => 4,
                QuantizedFormat.Angle => 4,
                QuantizedFormat.Float2 => 8,
                QuantizedFormat.Float3 => 12,
                QuantizedFormat.Float4 => 16,
                QuantizedFormat.Rotation => 16,
                _ => -1,
            };
            if (expected < 0 || sizeof(T) != expected)
                RefuseFormat(typeof(T), format);
            return format;
        }

        private static void RefuseFormat(Type type, QuantizedFormat format)
            => throw new ArgumentException($"{type.Name} does not match quantized format {format}.", nameof(format));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Read<T>(int* words, int q, QuantizedFormat format) where T : unmanaged
            => format == QuantizedFormat.None ? *(T*)words : ReadQuantized<T>(words, q, format);

        private static T ReadQuantized<T>(int* words, int q, QuantizedFormat format) where T : unmanaged
        {
            switch (format)
            {
                case QuantizedFormat.Float1:
                    {
                        float v = Quantization.Decode(words[0], q);
                        return *(T*)&v;
                    }
                case QuantizedFormat.Float2:
                    {
                        Float2 v = Quantization.ReadFloat2(words, q);
                        return *(T*)&v;
                    }
                case QuantizedFormat.Float3:
                    {
                        Float3 v = Quantization.ReadFloat3(words, q);
                        return *(T*)&v;
                    }
                case QuantizedFormat.Float4:
                    {
                        Float4 v = Quantization.ReadFloat4(words, q);
                        return *(T*)&v;
                    }
                case QuantizedFormat.Rotation:
                    {
                        Float4 v = Quantization.ReadRotation(words, q);
                        return *(T*)&v;
                    }
                case QuantizedFormat.Angle:
                    {
                        float v = Quantization.WrapAngle(Quantization.Decode(words[0], q));
                        return *(T*)&v;
                    }
                default:
                    return *(T*)words;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T>(int* words, T value, int q, QuantizedFormat format, bool keepHysteresis) where T : unmanaged
        {
            if (format == QuantizedFormat.None)
            {
                *(T*)words = value;
                return;
            }

            WriteQuantized(words, value, q, format, keepHysteresis);
        }

        private static void WriteQuantized<T>(int* words, T value, int q, QuantizedFormat format, bool keepHysteresis) where T : unmanaged
        {
            switch (format)
            {
                case QuantizedFormat.Float1:
                    words[0] = Quantization.Encode(*(float*)&value, q);
                    return;
                case QuantizedFormat.Float2:
                    Quantization.WriteFloat2(words, *(Float2*)&value, q);
                    return;
                case QuantizedFormat.Float3:
                    Quantization.WriteFloat3(words, *(Float3*)&value, q);
                    return;
                case QuantizedFormat.Float4:
                    Quantization.WriteFloat4(words, *(Float4*)&value, q);
                    return;
                case QuantizedFormat.Rotation:
                    if (!keepHysteresis)
                        words[3] = 0;
                    Quantization.WriteRotation(words, *(Float4*)&value, q);
                    return;
                case QuantizedFormat.Angle:
                    words[0] = Quantization.EncodeAngle(*(float*)&value, q);
                    return;
                default:
                    *(T*)words = value;
                    return;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Encode<T>(T value, int q, QuantizedFormat format) where T : unmanaged
        {
            if (format == QuantizedFormat.None)
                return value;
            T encoded = default;
            WriteQuantized((int*)&encoded, value, q, format, keepHysteresis: false);
            return encoded;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Equal<T>(int* slot, T* encodedCanonical, T rawItem, int q, QuantizedFormat format) where T : unmanaged
        {
            if (Bits<T>.Equal((T*)slot, encodedCanonical))
                return true;
            return format == QuantizedFormat.Rotation && slot[3] != ((int*)encodedCanonical)[3] && EqualRotation(slot, (int*)encodedCanonical, rawItem, q);
        }

        private static bool EqualRotation<T>(int* slot, int* encodedCanonical, T rawItem, int q) where T : unmanaged
        {
            int* tmp = stackalloc int[4];
            tmp[3] = slot[3];
            Quantization.WriteRotation(tmp, *(Float4*)&rawItem, q);
            if (tmp[0] == slot[0] && tmp[1] == slot[1] && tmp[2] == slot[2] && tmp[3] == slot[3])
                return true;
            tmp[3] = 0;
            Quantization.WriteRotation(tmp, Quantization.ReadRotation(slot, q), q);
            return tmp[0] == encodedCanonical[0] && tmp[1] == encodedCanonical[1] && tmp[2] == encodedCanonical[2] && tmp[3] == encodedCanonical[3];
        }
    }

    /// <summary>A collection view is bound to the state of one entity. As an element, a key or a field
    /// of either it would be a pointer replicated as data, so it is refused. Checked once per type.</summary>
    internal static class Element<T> where T : unmanaged
    {
        private static readonly Type _view = ViewIn(typeof(T), 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Check()
        {
            if (_view != null)
                Refuse();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Refuse()
            => throw new NotSupportedException($"{typeof(T)} is or holds a {_view.Name}. A network collection cannot be an element or a key of " +
                                               "another, nor a field of one: bind it over an entity's state directly.");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Type ViewIn(Type t, int depth)
        {
            if (t.IsPrimitive || t.IsEnum || t.IsPointer || depth > 32)
                return null;
            if (t.IsDefined(typeof(NetworkCollectionAttribute), false))
                return t;
            foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (ViewIn(f.FieldType, depth + 1) is Type view)
                    return view;
            return null;
        }
    }

    /// <summary>Elements are compared and hashed by their bytes: the same on every peer and every
    /// runtime, with no boxing and no need for IEquatable. A type with padding cannot be compared
    /// that way, because equal values may differ in bytes nobody set, so it is refused.</summary>
    internal static unsafe class Bits<T> where T : unmanaged
    {
        private static readonly bool _exact = Leaves(typeof(T)) == sizeof(T);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Check()
        {
            if (!_exact)
                Refuse();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Refuse()
            => throw new NotSupportedException($"{typeof(T)} has padding bytes, so its values cannot be compared by their bytes. " +
                                               "Order its fields so none is padded, or give it an explicit layout.");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Equal(T* a, T* b)
        {
            byte* x = (byte*)a, y = (byte*)b;
            for (int i = 0; i < sizeof(T); i++)
                if (x[i] != y[i])
                    return false;
            return true;
        }

        /// <summary>The hash that places a key. It decides where a key sits in replicated state, so
        /// every peer must compute the same one: changing it changes the state layout.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Hash(T* key)
        {
            uint h = Fnv1a.Hash32((byte*)key, sizeof(T));
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            return h ^ (h >> 16);
        }

        private static int Leaves(Type t)
        {
            if (t.IsEnum)
                t = Enum.GetUnderlyingType(t);
            if (t.IsPointer || t == typeof(IntPtr) || t == typeof(UIntPtr))
                return IntPtr.Size;
            if (t.IsPrimitive)
                switch (Type.GetTypeCode(t))
                {
                    case TypeCode.Boolean:
                    case TypeCode.Byte:
                    case TypeCode.SByte:
                        return 1;
                    case TypeCode.Char:
                    case TypeCode.Int16:
                    case TypeCode.UInt16:
                        return 2;
                    case TypeCode.Int32:
                    case TypeCode.UInt32:
                    case TypeCode.Single:
                        return 4;
                    default:
                        return 8;
                }

            bool placed = t.IsExplicitLayout;
            int  sum    = 0;
            foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var buffer = f.GetCustomAttribute<FixedBufferAttribute>();
                int bytes  = buffer != null ? Leaves(buffer.ElementType) * buffer.Length : Leaves(f.FieldType);
                sum = placed ? Math.Max(sum, f.GetCustomAttribute<System.Runtime.InteropServices.FieldOffsetAttribute>().Value + bytes) : sum + bytes;
            }

            return placed ? Math.Max(sum, t.StructLayoutAttribute.Size) : sum;
        }
    }
}
