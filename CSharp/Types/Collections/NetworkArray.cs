using System;
using System.Runtime.CompilerServices;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;

namespace Netick
{
    /// <summary>A fixed-size array over an entity's state words that allocates nothing. Copies are views of the same
    /// state: take one per access, and never keep one past its entity's lifetime.</summary>
    [NetworkCollection(0, 0)]
    public unsafe struct NetworkArray<T> : IEnumerable<T> where T : unmanaged
    {
        [ThreadStatic] private static List<T> _starting;

        private readonly int*            _base;
        private readonly int             _len;
        private readonly int             _ew;
        private readonly int             _q;
        private readonly bool            _readOnly;
        private readonly QuantizedFormat _format;

        /// <summary>Bytes a NetworkArray of `length` T occupies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BytesFor(int length) => NetworkState.Bytes((long)length * ((sizeof(T) + 3) / 4));

        /// <summary>The starting values of a networked property, in its initializer:
        /// <c>{ get; } = new NetworkArray&lt;int&gt;(4) { 1, 2, 3 };</c>. The elements after the last one listed
        /// start at zero. Anywhere else it is an array without state, as one bound to nothing.</summary>
        public NetworkArray(int capacity) : this(null, capacity)
        {
            _starting ??= new List<T>();
            _starting.Clear();
        }

        internal NetworkArray(int* elemBase, int length, bool readOnly = false, int q = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            _readOnly = readOnly;
            _base     = elemBase;
            _len      = length;
            _ew       = (sizeof(T) + 3) / 4;
            _format   = format;
            _q        = format == QuantizedFormat.None ? 0 : q;
        }

        /// <summary>A read-only view over words that are not an entity's live state: the previous value
        /// in a change callback, a recorded frame. Valid only while that memory is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkArray<T> ReadOnly(int* words, int length, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkArray<T>(words, length, readOnly: true, inversePrecision, format);
        }

        /// <summary>A view over words the caller holds and sized with <see cref="BytesFor"/>, such as its own slice of an
        /// entity's state. Null words read as empty, like a view bound before its entity has state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkArray<T> Over(int* words, int length, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            Element<T>.Check();
            if (length < 0)
                throw new ArgumentOutOfRangeException(nameof(length));
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkArray<T>(words, length, readOnly, inversePrecision, format);
        }

        /// <summary>Bind a view over the array stored at the 4-byte-aligned `byteOffset` in state. Writing is
        /// allowed either way: Step detects state owner changes, while prediction calls
        /// DetectLocalWrites once after proxy writes join. Views stay valid through destruction
        /// callbacks, where writes are never synced, and expire at batch end/pop.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkArray<T> Bind(NetickWorld world, NetickEntityId entity, int byteOffset, int length, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
            => Over(NetworkState.Bind(world, entity, byteOffset, BytesFor(length), ref readOnly), length, readOnly, inversePrecision, format);

        public int Length { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _len; }

        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if ((uint)index >= (uint)_len)
                    throw new IndexOutOfRangeException($"NetworkArray index {index} outside [0,{_len}).");
                if (_base == null)
                    return default;
                return ElementCodec.Read<T>(_base + index * _ew, _q, _format);
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if ((uint)index >= (uint)_len)
                    throw new IndexOutOfRangeException($"NetworkArray index {index} outside [0,{_len}).");
                if (_base == null)
                    return;
                if (_readOnly)
                    throw new InvalidOperationException("This view is read-only.");
                ElementCodec.Write(_base + index * _ew, value, _q, _format, keepHysteresis: true);
            }
        }

        /// <summary>The next starting value of an initializer.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void Add(T value)
        {
            if (_base != null)
                throw new InvalidOperationException("A NetworkArray has a fixed length: assign its elements.");
            if (_starting == null || _starting.Count >= _len)
                throw new IndexOutOfRangeException($"More starting values than the NetworkArray's capacity of {_len}.");
            _starting.Add(value);
        }

        /// <summary>Generated code: what an initializer listed.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static T[] StartingValues(NetworkArray<T> initializer)
        {
            T[] values = _starting == null ? Array.Empty<T>() : _starting.ToArray();
            _starting?.Clear();
            return values;
        }

        /// <summary>Write one element. The same as assigning through the indexer, which C# refuses on a
        /// view read straight off a property (CS1612): <c>Items.Set(i, v)</c> works there.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(int index, T value)
        {
            NetworkArray<T> self = this;
            self[index] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Enumerator             GetEnumerator() => new Enumerator(this);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.      GetEnumerator() => GetEnumerator();

        public struct Enumerator : IEnumerator<T>
        {
            private readonly NetworkArray<T> _a;
            private int                      _i;
            internal Enumerator(NetworkArray<T> a)
            {
                _a = a;
                _i = -1;
            }
            public T           Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _a[_i]; }
            object IEnumerator.Current => Current;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext() => ++_i < _a._len;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset()    => _i = -1;
            public void Dispose() { }
        }
    }
}
