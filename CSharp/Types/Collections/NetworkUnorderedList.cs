using System;
using System.Runtime.CompilerServices;
using System.Collections;
using System.Collections.Generic;

namespace Netick
{
    /// <summary>A fixed-capacity list over an entity's state words that allocates nothing. It is unordered: a removal
    /// moves the last element into the gap, so it rewrites one element instead of every one after it. Copies are views
    /// of the same state: take one per access and do not cache it across frames.</summary>
    [NetworkCollection(1, 0)]
    public unsafe struct NetworkUnorderedList<T> : IEnumerable<T> where T : unmanaged
    {
        private const int Header = 1;   // [0]=Count

        private readonly int*            _base;
        private readonly int             _cap;
        private readonly int             _ew;
        private readonly int             _q;
        private readonly bool            _readOnly;
        private readonly QuantizedFormat _format;

        /// <summary>Bytes a NetworkUnorderedList of `capacity` T occupies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BytesFor(int capacity) => NetworkState.Bytes(Header + (long)capacity * ((sizeof(T) + 3) / 4));

        internal NetworkUnorderedList(int* baseWord, int capacity, bool readOnly = false, int q = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            _readOnly = readOnly;
            _base     = baseWord;
            _cap      = capacity;
            _ew       = (sizeof(T) + 3) / 4;
            _format   = format;
            _q        = format == QuantizedFormat.None ? 0 : q;
        }

        /// <summary>A read-only view over words that are not an entity's live state: the previous value
        /// in a change callback, a recorded frame. Valid only while that memory is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkUnorderedList<T> ReadOnly(int* words, int capacity, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkUnorderedList<T>(words, capacity, readOnly: true, inversePrecision, format);
        }

        /// <summary>A view over words the caller holds and sized with <see cref="BytesFor"/>, such as its own slice of an
        /// entity's state. Null words read as empty, like a view bound before its entity has state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkUnorderedList<T> Over(int* words, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            Element<T>.Check();
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkUnorderedList<T>(words, capacity, readOnly, inversePrecision, format);
        }

        /// <summary>Bind a view over the list stored at the 4-byte-aligned `byteOffset` in state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkUnorderedList<T> Bind(NetickWorld world, NetickEntityId entity, int byteOffset, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
            => Over(NetworkState.Bind(world, entity, byteOffset, BytesFor(capacity), ref readOnly), capacity, readOnly, inversePrecision, format);

        public int  Capacity { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _cap; }
        public int  Count    { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _base == null ? 0 : Math.Clamp(_base[0], 0, _cap); }   // a replicated word: kept in range
        public bool IsEmpty  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0; }
        public bool IsFull   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count >= _cap; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int* ElementWords(int index) => _base + Header + index * _ew;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T*   Element(int index)      => (T*)ElementWords(index);

        public T this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if ((uint)index >= (uint)Count)
                    throw new IndexOutOfRangeException($"NetworkUnorderedList index {index} outside [0,{Count}).");
                return ElementCodec.Read<T>(ElementWords(index), _q, _format);
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                NetworkState.Writable(_readOnly);
                if ((uint)index >= (uint)Count)
                    throw new IndexOutOfRangeException($"NetworkUnorderedList index {index} outside [0,{Count}).");
                ElementCodec.Write(ElementWords(index), value, _q, _format, keepHysteresis: true);
            }
        }

        /// <summary>Write one element. The same as assigning through the indexer, which C# refuses on a
        /// view read straight off a property (CS1612): <c>Items.Set(i, v)</c> works there.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(int index, T value)
        {
            NetworkUnorderedList<T> self = this;
            self[index] = value;
        }

        /// <summary>Add at the end. Throws if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(T item)
        {
            if (!TryAdd(item) && _base != null)
                NetworkState.Full("NetworkUnorderedList");
        }

        /// <summary>Add at the end; false if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAdd(T item)
        {
            NetworkState.Writable(_readOnly);
            int count = Count;
            if (_base == null || count >= _cap)
                return false;
            ElementCodec.Write(ElementWords(count), item, _q, _format, keepHysteresis: false);
            _base[0] = count + 1;
            return true;
        }

        /// <summary>Remove the element at `index` by moving the last element into its place: the order
        /// of the rest is not kept.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveAt(int index)
        {
            NetworkState.Writable(_readOnly);
            int count = Count;
            if ((uint)index >= (uint)count)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (index != count - 1)
                *Element(index) = *Element(count - 1);
            _base[0] = count - 1;
        }

        /// <summary>Remove the first element equal to `item`, as <see cref="RemoveAt"/> does. False if there is none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Remove(T item)
        {
            int index = IndexOf(item);
            if (index < 0)
                return false;
            RemoveAt(index);
            return true;
        }

        /// <summary>The index of the first element whose bytes equal `item`'s, or -1.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int IndexOf(T item)
        {
            Bits<T>.Check();
            T encoded = ElementCodec.Encode(item, _q, _format);
            for (int i = 0, n = Count; i < n; i++)
                if (ElementCodec.Equal(ElementWords(i), &encoded, item, _q, _format))
                    return i;
            return -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(T item) => IndexOf(item) >= 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear()
        {
            NetworkState.Writable(_readOnly);
            if (_base != null)
                _base[0] = 0;
        }

        /// <summary>Copy the elements, first to last, into `to`. Returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<T> to)
        {
            int count = Count;
            if (to.Length < count)
                throw new ArgumentException("The destination is too short.", nameof(to));
            for (int i = 0; i < count; i++)
                to[i] = ElementCodec.Read<T>(ElementWords(i), _q, _format);
            return count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Enumerator             GetEnumerator() => new Enumerator(this);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.      GetEnumerator() => GetEnumerator();

        /// <summary>First to last. Snapshot of Count at creation.</summary>
        public struct Enumerator : IEnumerator<T>
        {
            private readonly NetworkUnorderedList<T> _l;
            private readonly int                     _count;
            private int                              _i;
            internal Enumerator(NetworkUnorderedList<T> l)
            {
                _l     = l;
                _count = l.Count;
                _i     = -1;
            }
            public T           Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ElementCodec.Read<T>(_l.ElementWords(_i), _l._q, _l._format); }
            object IEnumerator.Current => Current;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext() => ++_i < _count;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset()    => _i = -1;
            public void Dispose() { }
        }
    }
}
