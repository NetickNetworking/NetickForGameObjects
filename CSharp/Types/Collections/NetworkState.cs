using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Netick
{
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
