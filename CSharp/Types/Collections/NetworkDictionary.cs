using System;
using System.Runtime.CompilerServices;
using System.Collections;
using System.Collections.Generic;

namespace Netick
{
    /// <summary>A fixed-capacity hash map over an entity's state words that allocates nothing. Keys are placed and
    /// compared by their bytes, the same on every peer. Copies are views of the same state: take one per access and do
    /// not cache it across frames.</summary>
    [NetworkCollection(1, 2)]
    public unsafe struct NetworkDictionary<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>>
        where TKey : unmanaged
        where TValue : unmanaged
    {
        // The words are a count, one bucket per unit of capacity, then the entries. Entries are packed: the live ones
        // are exactly the first Count, so iteration walks them in a row and removal moves the last entry into the gap.
        // A bucket and an entry's link hold an entry index plus one, so all-zero state is an empty map.

        private const int Header = 1;   // [0]=Count

        private readonly int*            _base;
        private readonly int             _cap;
        private readonly int             _kw;
        private readonly int             _ew;     // entry size in words: link, key, value
        private readonly int             _q;
        private readonly bool            _readOnly;
        private readonly QuantizedFormat _keyFormat;
        private readonly QuantizedFormat _valueFormat;

        private static int EntryWords { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => 1 + (sizeof(TKey) + 3) / 4 + (sizeof(TValue) + 3) / 4; }

        /// <summary>Bytes a NetworkDictionary of `capacity` entries occupies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BytesFor(int capacity) => NetworkState.Bytes(Header + (long)capacity * (1 + EntryWords));

        internal NetworkDictionary(int* baseWord, int capacity, bool readOnly = false, int q = 0, QuantizedFormat keyFormat = QuantizedFormat.None, QuantizedFormat valueFormat = QuantizedFormat.None)
        {
            _readOnly    = readOnly;
            _base        = baseWord;
            _cap         = capacity;
            _kw          = (sizeof(TKey) + 3) / 4;
            _ew          = EntryWords;
            _keyFormat   = keyFormat;
            _valueFormat = valueFormat;
            _q           = keyFormat == QuantizedFormat.None && valueFormat == QuantizedFormat.None ? 0 : q;
        }

        /// <summary>A read-only view over words that are not an entity's live state: the previous value
        /// in a change callback, a recorded frame. Valid only while that memory is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkDictionary<TKey, TValue> ReadOnly(int* words, int capacity, int inversePrecision = 0, QuantizedFormat keyFormat = QuantizedFormat.None, QuantizedFormat valueFormat = QuantizedFormat.None)
        {
            keyFormat   = ElementCodec.Validate<TKey>(inversePrecision, keyFormat);
            valueFormat = ElementCodec.Validate<TValue>(inversePrecision, valueFormat);
            return new NetworkDictionary<TKey, TValue>(words, capacity, readOnly: true, inversePrecision, keyFormat, valueFormat);
        }

        /// <summary>A view over words the caller holds and sized with <see cref="BytesFor"/>, such as its own slice of an
        /// entity's state. Null words read as empty, like a view bound before its entity has state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkDictionary<TKey, TValue> Over(int* words, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat keyFormat = QuantizedFormat.None, QuantizedFormat valueFormat = QuantizedFormat.None)
        {
            Element<TKey>.Check();
            Element<TValue>.Check();
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            Bits<TKey>.Check();
            keyFormat   = ElementCodec.Validate<TKey>(inversePrecision, keyFormat);
            valueFormat = ElementCodec.Validate<TValue>(inversePrecision, valueFormat);
            return new NetworkDictionary<TKey, TValue>(words, capacity, readOnly, inversePrecision, keyFormat, valueFormat);
        }

        /// <summary>Bind a view over the dictionary stored at the 4-byte-aligned `byteOffset` in state.
        /// Throws for a key type with padding, whose values cannot be compared by their bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkDictionary<TKey, TValue> Bind(NetickWorld world, NetickEntityId entity, int byteOffset, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat keyFormat = QuantizedFormat.None, QuantizedFormat valueFormat = QuantizedFormat.None)
            => Over(NetworkState.Bind(world, entity, byteOffset, BytesFor(capacity), ref readOnly), capacity, readOnly, inversePrecision, keyFormat, valueFormat);

        public int  Capacity { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _cap; }
        public int  Count    { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _base == null ? 0 : Math.Clamp(_base[0], 0, _cap); }   // a replicated word: kept in range
        public bool IsEmpty  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0; }
        public bool IsFull   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count >= _cap; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int*   Bucket(TKey* key)     => _base + Header + (int)(Bits<TKey>.Hash(key) % (uint)_cap);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int*   Entry(int index)      => _base + Header + _cap + index * _ew; // word 0 is its link
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private TKey*  KeyOf(int index)      => (TKey*)(Entry(index) + 1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int*   ValueWords(int index) => Entry(index) + 1 + _kw;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private TKey   ReadKey(int index)    => ElementCodec.Read<TKey>((int*)KeyOf(index), _q, _keyFormat);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private TValue ReadValue(int index)  => ElementCodec.Read<TValue>(ValueWords(index), _q, _valueFormat);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void   WriteValue(int index, TValue value, bool keepHysteresis)
            => ElementCodec.Write(ValueWords(index), value, _q, _valueFormat, keepHysteresis);

        // The entry holding the key, or -1. Links are replicated words: one that leaves the live
        // entries ends the chain, and a chain is never followed for more steps than there are entries.
        private int Find(TKey* key)
        {
            int count = Count;
            if (count == 0)
                return -1;
            int e = *Bucket(key) - 1;
            for (int steps = 0; (uint)e < (uint)count && steps < count; steps++)
            {
                if (Bits<TKey>.Equal(KeyOf(e), key))
                    return e;
                e = *Entry(e) - 1;
            }

            return -1;
        }

        // The word that points at entry `index` in the chain of its key: a bucket, or another entry's
        // link. Null when corrupted state does not lead there.
        private int* LinkTo(int index, int count)
        {
            int* link = Bucket(KeyOf(index));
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

        /// <summary>The value of `key`. Getting throws if the key is absent; setting adds or replaces,
        /// and throws if the key is new and the dictionary is full.</summary>
        public TValue this[TKey key]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!TryGetValue(key, out TValue value))
                    throw new KeyNotFoundException();
                return value;
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                NetworkState.Writable(_readOnly);
                if (_base == null)
                    return;
                TKey encoded = ElementCodec.Encode(key, _q, _keyFormat);
                int  e       = Find(&encoded);
                if (e >= 0)
                    WriteValue(e, value, keepHysteresis: true);
                else if (!Insert(&encoded, value))
                    NetworkState.Full("NetworkDictionary");
            }
        }

        /// <summary>Add or replace the value of `key`. The same as assigning through the indexer, which
        /// C# refuses on a view read straight off a property (CS1612).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(TKey key, TValue value)
        {
            NetworkDictionary<TKey, TValue> self = this;
            self[key] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(TKey key, out TValue value)
        {
            TKey encoded = ElementCodec.Encode(key, _q, _keyFormat);
            int  e       = Find(&encoded);
            value = e >= 0 ? ReadValue(e) : default;
            return e >= 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsKey(TKey key)
        {
            TKey encoded = ElementCodec.Encode(key, _q, _keyFormat);
            return Find(&encoded) >= 0;
        }

        /// <summary>True when some value's bytes equal `value`'s. Walks every entry.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsValue(TValue value)
        {
            Bits<TValue>.Check();
            TValue encoded = ElementCodec.Encode(value, _q, _valueFormat);
            for (int i = 0, n = Count; i < n; i++)
                if (ElementCodec.Equal(ValueWords(i), &encoded, value, _q, _valueFormat))
                    return true;
            return false;
        }

        /// <summary>Add a new key. Throws if the key is present or the dictionary is full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(TKey key, TValue value)
        {
            NetworkState.Writable(_readOnly);
            if (_base == null)
                return;
            TKey encoded = ElementCodec.Encode(key, _q, _keyFormat);
            if (Find(&encoded) >= 0)
                throw new ArgumentException("The key is already present.", nameof(key));
            if (!Insert(&encoded, value))
                NetworkState.Full("NetworkDictionary");
        }

        /// <summary>Add a new key; false if the key is present or the dictionary is full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAdd(TKey key, TValue value)
        {
            NetworkState.Writable(_readOnly);
            if (_base == null)
                return false;
            TKey encoded = ElementCodec.Encode(key, _q, _keyFormat);
            return Find(&encoded) < 0 && Insert(&encoded, value);
        }

        private bool Insert(TKey* key, TValue value)
        {
            int count = Count;
            if (count >= _cap)
                return false;
            int* bucket = Bucket(key);
            *Entry(count) = *bucket;
            *KeyOf(count) = *key;
            WriteValue(count, value, keepHysteresis: false);
            *bucket  = count + 1;
            _base[0] = count + 1;
            return true;
        }

        /// <summary>Remove `key`; false if it is absent.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Remove(TKey key) => Remove(key, out _);

        /// <summary>Remove `key` and hand back its value; false if it is absent.</summary>
        public bool Remove(TKey key, out TValue value)
        {
            NetworkState.Writable(_readOnly);
            TKey encoded = ElementCodec.Encode(key, _q, _keyFormat);
            int  e       = Find(&encoded);
            if (e < 0)
            {
                value = default;
                return false;
            }

            value = ReadValue(e);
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
            return true;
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
        public Enumerator                                                               GetEnumerator() => new Enumerator(this);
        IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.                                                        GetEnumerator() => GetEnumerator();

        /// <summary>Every entry once, in no promised order. Snapshot of Count at creation; do not add
        /// or remove while enumerating.</summary>
        public struct Enumerator : IEnumerator<KeyValuePair<TKey, TValue>>
        {
            private readonly NetworkDictionary<TKey, TValue> _d;
            private readonly int                             _count;
            private int                                      _i;
            internal Enumerator(NetworkDictionary<TKey, TValue> d)
            {
                _d     = d;
                _count = d.Count;
                _i     = -1;
            }
            public KeyValuePair<TKey, TValue> Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new KeyValuePair<TKey, TValue>(_d.ReadKey(_i), _d.ReadValue(_i)); }
            object IEnumerator.               Current => Current;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext() => ++_i < _count;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset()    => _i = -1;
            public void Dispose() { }
        }
    }
}
