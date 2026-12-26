using System;
using System.Runtime.CompilerServices;
using System.Collections;
using System.Collections.Generic;

namespace Netick
{
    /// <summary>A fixed-capacity hash set over an entity's state words that allocates nothing. Items are placed and
    /// compared by their bytes, the same on every peer. Copies are views of the same state: take one per access and do
    /// not cache it across frames.</summary>
    [NetworkCollection(1, 2)]
    public unsafe struct NetworkHashSet<T> : IEnumerable<T> where T : unmanaged
    {
        // Laid out as NetworkDictionary is, without values: a count, one bucket per unit of capacity, then packed
        // entries of a link and an item. All-zero state is an empty set.

        private const int Header = 1;   // [0]=Count

        private readonly int*            _base;
        private readonly int             _cap;
        private readonly int             _ew;     // entry size in words: link, item
        private readonly int             _q;
        private readonly bool            _readOnly;
        private readonly QuantizedFormat _format;

        /// <summary>Bytes a NetworkHashSet of `capacity` T occupies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BytesFor(int capacity) => NetworkState.Bytes(Header + (long)capacity * (2 + (sizeof(T) + 3) / 4));

        internal NetworkHashSet(int* baseWord, int capacity, bool readOnly = false, int q = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            _readOnly = readOnly;
            _base     = baseWord;
            _cap      = capacity;
            _ew       = 1 + (sizeof(T) + 3) / 4;
            _format   = format;
            _q        = format == QuantizedFormat.None ? 0 : q;
        }

        /// <summary>A read-only view over words that are not an entity's live state: the previous value
        /// in a change callback, a recorded frame. Valid only while that memory is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkHashSet<T> ReadOnly(int* words, int capacity, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkHashSet<T>(words, capacity, readOnly: true, inversePrecision, format);
        }

        /// <summary>A view over words the caller holds and sized with <see cref="BytesFor"/>, such as its own slice of an
        /// entity's state. Null words read as empty, like a view bound before its entity has state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkHashSet<T> Over(int* words, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            Element<T>.Check();
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            Bits<T>.Check();
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkHashSet<T>(words, capacity, readOnly, inversePrecision, format);
        }

        /// <summary>Bind a view over the set stored at the 4-byte-aligned `byteOffset` in state. Throws
        /// for an item type with padding, whose values cannot be compared by their bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkHashSet<T> Bind(NetickWorld world, NetickEntityId entity, int byteOffset, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
            => Over(NetworkState.Bind(world, entity, byteOffset, BytesFor(capacity), ref readOnly), capacity, readOnly, inversePrecision, format);

        public int  Capacity { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _cap; }
        public int  Count    { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _base == null ? 0 : Math.Clamp(_base[0], 0, _cap); }   // a replicated word: kept in range
        public bool IsEmpty  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0; }
        public bool IsFull   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count >= _cap; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int* Bucket(T* item)   => _base + Header + (int)(Bits<T>.Hash(item) % (uint)_cap);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int* Entry(int index)  => _base + Header + _cap + index * _ew; // word 0 is its link
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T*   ItemOf(int index) => (T*)(Entry(index) + 1);

        // The entry holding the item, or -1. Links are replicated words: one that leaves the live
        // entries ends the chain, and a chain is never followed for more steps than there are entries.
        private int Find(T* item)
        {
            int count = Count;
            if (count == 0)
                return -1;
            int e = *Bucket(item) - 1;
            for (int steps = 0; (uint)e < (uint)count && steps < count; steps++)
            {
                if (Bits<T>.Equal(ItemOf(e), item))
                    return e;
                e = *Entry(e) - 1;
            }

            return -1;
        }

        private int* LinkTo(int index, int count)
        {
            int* link = Bucket(ItemOf(index));
            for (int steps = 0; steps < count; steps++)
            {
                int e = *link - 1;
                if (e == index)
                    return link;
                if ((uint)e >= (uint)count)
                    break;
                link = Entry(e);
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T ReadItem(int index) => ElementCodec.Read<T>((int*)ItemOf(index), _q, _format);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(T item)
        {
            T encoded = ElementCodec.Encode(item, _q, _format);
            return Find(&encoded) >= 0;
        }

        /// <summary>Add `item`; false if it is present. Throws if it is new and the set is full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Add(T item)
        {
            NetworkState.Writable(_readOnly);
            if (_base == null)
                return false;
            T encoded = ElementCodec.Encode(item, _q, _format);
            if (Find(&encoded) >= 0)
                return false;
            if (!Insert(&encoded))
                NetworkState.Full("NetworkHashSet");
            return true;
        }

        /// <summary>Add `item`; false if it is present or the set is full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAdd(T item)
        {
            NetworkState.Writable(_readOnly);
            if (_base == null)
                return false;
            T encoded = ElementCodec.Encode(item, _q, _format);
            return Find(&encoded) < 0 && Insert(&encoded);
        }

        private bool Insert(T* item)
        {
            int count = Count;
            if (count >= _cap)
                return false;
            int* bucket = Bucket(item);
            *Entry(count)  = *bucket;
            *ItemOf(count) = *item;
            *bucket        = count + 1;
            _base[0]       = count + 1;
            return true;
        }

        /// <summary>Remove `item`; false if it is absent.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Remove(T item)
        {
            NetworkState.Writable(_readOnly);
            T   encoded = ElementCodec.Encode(item, _q, _format);
            int e       = Find(&encoded);
            if (e < 0)
                return false;
            RemoveEntry(e);
            return true;
        }

        private void RemoveEntry(int e)
        {
            int count = Count, last = count - 1;
            int* link = LinkTo(e, count);
            if (link != null)
                *link = *Entry(e);
            if (e != last)
            {
                int* toLast = LinkTo(last, count);
                if (toLast != null)
                    *toLast = e + 1;
                MemoryAllocation.Copy(Entry(e), Entry(last), _ew * 4L);
            }

            _base[0] = last;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear()
        {
            NetworkState.Writable(_readOnly);
            if (_base == null)
                return;
            _base[0] = 0;
            MemoryAllocation.Clear(_base + Header, _cap * 4L);   // the buckets; entries are unreachable
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool SameCodec(NetworkHashSet<T> other) => _format == other._format && _q == other._q;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool SameAs(NetworkHashSet<T> other) => _base == other._base && SameCodec(other);

        /// <summary>Add every item of `other`. Throws if they do not all fit.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void UnionWith(NetworkHashSet<T> other)
        {
            if (SameAs(other))
                return;
            for (int i = 0, n = other.Count; i < n; i++)
                Add(other.ReadItem(i));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void UnionWith(ReadOnlySpan<T> other)
        {
            for (int i = 0; i < other.Length; i++)
                Add(other[i]);
        }

        /// <summary>Remove every item of `other`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ExceptWith(NetworkHashSet<T> other)
        {
            if (SameAs(other))
            {
                Clear();
                return;
            }

            for (int i = 0, n = other.Count; i < n; i++)
                Remove(other.ReadItem(i));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ExceptWith(ReadOnlySpan<T> other)
        {
            for (int i = 0; i < other.Length; i++)
                Remove(other[i]);
        }

        /// <summary>Keep only the items also in `other`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void IntersectWith(NetworkHashSet<T> other)
        {
            NetworkState.Writable(_readOnly);
            if (SameAs(other))
                return;
            bool sameCodec = SameCodec(other);
            // From the end: a removal moves the last entry, already examined, into the gap.
            for (int i = Count - 1; i >= 0; i--)
                if (sameCodec ? other.Find(ItemOf(i)) < 0 : !other.Contains(ReadItem(i)))
                    RemoveEntry(i);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void IntersectWith(ReadOnlySpan<T> other)
        {
            NetworkState.Writable(_readOnly);
            for (int i = Count - 1; i >= 0; i--)
                if (!Holds(other, ItemOf(i)))
                    RemoveEntry(i);
        }

        /// <summary>Keep the items in exactly one of the two sets. Throws if they do not all fit.</summary>
        public void SymmetricExceptWith(NetworkHashSet<T> other)
        {
            if (SameAs(other))
            {
                Clear();
                return;
            }

            for (int i = 0, n = other.Count; i < n; i++)
            {
                T item = other.ReadItem(i);
                if (!Remove(item))
                    Add(item);
            }
        }

        /// <summary>True when the two share an item.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Overlaps(NetworkHashSet<T> other)
        {
            bool sameCodec = SameCodec(other);
            for (int i = 0, n = other.Count; i < n; i++)
                if (sameCodec ? Find(other.ItemOf(i)) >= 0 : Contains(other.ReadItem(i)))
                    return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Overlaps(ReadOnlySpan<T> other)
        {
            for (int i = 0; i < other.Length; i++)
                if (Contains(other[i]))
                    return true;
            return false;
        }

        /// <summary>True when every item of this set is in `other`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsSubsetOf(NetworkHashSet<T> other)
        {
            bool sameCodec = SameCodec(other);
            for (int i = 0, n = Count; i < n; i++)
                if (sameCodec ? other.Find(ItemOf(i)) < 0 : !other.Contains(ReadItem(i)))
                    return false;
            return true;
        }

        /// <summary>True when the two hold the same items.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool SetEquals(NetworkHashSet<T> other) => Count == other.Count && IsSubsetOf(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Holds(ReadOnlySpan<T> span, T* item)
        {
            if (_format == QuantizedFormat.None)
            {
                fixed (T* p = span)
                    for (int i = 0; i < span.Length; i++)
                        if (Bits<T>.Equal(p + i, item))
                            return true;
                return false;
            }

            for (int i = 0; i < span.Length; i++)
            {
                T encoded = ElementCodec.Encode(span[i], _q, _format);
                if (Bits<T>.Equal(&encoded, item))
                    return true;
            }

            return false;
        }

        /// <summary>Copy the items into `to`, in no promised order. Returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<T> to)
        {
            int count = Count;
            if (to.Length < count)
                throw new ArgumentException("The destination is too short.", nameof(to));
            for (int i = 0; i < count; i++)
                to[i] = ReadItem(i);
            return count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Enumerator             GetEnumerator() => new Enumerator(this);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.      GetEnumerator() => GetEnumerator();

        /// <summary>Every item once, in no promised order. Snapshot of Count at creation; do not add
        /// or remove while enumerating.</summary>
        public struct Enumerator : IEnumerator<T>
        {
            private readonly NetworkHashSet<T> _s;
            private readonly int               _count;
            private int                        _i;
            internal Enumerator(NetworkHashSet<T> s)
            {
                _s     = s;
                _count = s.Count;
                _i     = -1;
            }
            public T           Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _s.ReadItem(_i); }
            object IEnumerator.Current => Current;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext() => ++_i < _count;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset()    => _i = -1;
            public void Dispose() { }
        }
    }
}
