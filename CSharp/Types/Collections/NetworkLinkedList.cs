using System;
using System.Runtime.CompilerServices;
using System.Collections;
using System.Collections.Generic;

namespace Netick
{
    /// <summary>Names a node of a <see cref="NetworkLinkedList{T}"/> until that node is removed. A
    /// plain value: it can itself be kept in networked state. The default value names no node.</summary>
    public readonly struct NetworkLinkedListNode : IEquatable<NetworkLinkedListNode>
    {
        private readonly int _id;   // slot + 1, so default is no node

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NetworkLinkedListNode(int slot) => _id = slot + 1;

        internal int Slot { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _id - 1; }

        /// <summary>False for the value that names no node: past either end, or nothing found.</summary>
        public bool Exists { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _id > 0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(NetworkLinkedListNode other) => _id == other._id;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)                  => obj is NetworkLinkedListNode other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int  GetHashCode()                       => _id;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkLinkedListNode a, NetworkLinkedListNode b) => a._id == b._id;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkLinkedListNode a, NetworkLinkedListNode b) => a._id != b._id;
    }

    /// <summary>A fixed-capacity list over an entity's state words, its nodes linked both ways, that allocates nothing.
    /// Inserting or removing anywhere rewrites a few words, never the other elements. A node is named by a
    /// <see cref="NetworkLinkedListNode"/>, valid until that node is removed. Copies are views of the same state: take
    /// one per access and do not cache it across frames.</summary>
    [NetworkCollection(5, 2)]
    public unsafe struct NetworkLinkedList<T> : IEnumerable<T> where T : unmanaged
    {
        // The words are a header, then one slot per unit of capacity: next, previous, value. Links hold a slot plus
        // one, so all-zero state is an empty list. A removed slot is marked free and reused; slots never used are
        // handed out in order.

        private const int Header = 5;   // [0]=Count, [1]=First+1, [2]=Last+1, [3]=free slot+1, [4]=slots ever used
        private const int Freed  = -1;  // in a slot's previous word: the slot is on the free chain

        private readonly int*            _base;
        private readonly int             _cap;
        private readonly int             _sw;     // slot size in words: next, previous, value
        private readonly int             _q;
        private readonly bool            _readOnly;
        private readonly QuantizedFormat _format;

        /// <summary>Bytes a NetworkLinkedList of `capacity` T occupies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BytesFor(int capacity) => NetworkState.Bytes(Header + (long)capacity * (2 + (sizeof(T) + 3) / 4));

        internal NetworkLinkedList(int* baseWord, int capacity, bool readOnly = false, int q = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            _readOnly = readOnly;
            _base     = baseWord;
            _cap      = capacity;
            _sw       = 2 + (sizeof(T) + 3) / 4;
            _format   = format;
            _q        = format == QuantizedFormat.None ? 0 : q;
        }

        /// <summary>A read-only view over words that are not an entity's live state: the previous value
        /// in a change callback, a recorded frame. Valid only while that memory is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkLinkedList<T> ReadOnly(int* words, int capacity, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkLinkedList<T>(words, capacity, readOnly: true, inversePrecision, format);
        }

        /// <summary>A view over words the caller holds and sized with <see cref="BytesFor"/>, such as its own slice of an
        /// entity's state. Null words read as empty, like a view bound before its entity has state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkLinkedList<T> Over(int* words, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            Element<T>.Check();
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkLinkedList<T>(words, capacity, readOnly, inversePrecision, format);
        }

        /// <summary>Bind a view over the list stored at the 4-byte-aligned `byteOffset` in state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkLinkedList<T> Bind(NetickWorld world, NetickEntityId entity, int byteOffset, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
            => Over(NetworkState.Bind(world, entity, byteOffset, BytesFor(capacity), ref readOnly), capacity, readOnly, inversePrecision, format);

        public int  Capacity { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _cap; }
        public int  Count    { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _base == null ? 0 : Math.Clamp(_base[0], 0, _cap); }   // a replicated word: kept in range
        public bool IsEmpty  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0; }
        public bool IsFull   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count >= _cap; }

        private int Used { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Clamp(_base[4], 0, _cap); }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int* Slot(int slot)       => _base + Header + slot * _sw; // [0]=next+1, [1]=previous+1
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int* ValueWords(int slot) => Slot(slot) + 2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Live(int slot) => _base != null && (uint)slot < (uint)Used && Slot(slot)[1] != Freed;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Follow(int link) => Live(link - 1) ? link - 1 : -1;

        private int FirstSlot { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0 ? -1 : Follow(_base[1]); }
        private int LastSlot  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0 ? -1 : Follow(_base[2]); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int NextSlot(int slot) => Live(slot) ? Follow(Slot(slot)[0]) : -1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int PrevSlot(int slot) => Live(slot) ? Follow(Slot(slot)[1]) : -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Require(NetworkLinkedListNode node)
        {
            if (!Live(node.Slot))
                throw new InvalidOperationException("The node is not in the NetworkLinkedList.");
            return node.Slot;
        }

        /// <summary>True for a node of this list that has not been removed.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsNode(NetworkLinkedListNode node) => Live(node.Slot);

        /// <summary>The first node; none when empty.</summary>
        public NetworkLinkedListNode First { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new NetworkLinkedListNode(FirstSlot); }

        /// <summary>The last node; none when empty.</summary>
        public NetworkLinkedListNode Last { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new NetworkLinkedListNode(LastSlot); }

        /// <summary>The node after `node`; none at the end.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkLinkedListNode Next(NetworkLinkedListNode node) => new NetworkLinkedListNode(NextSlot(node.Slot));

        /// <summary>The node before `node`; none at the start.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkLinkedListNode Previous(NetworkLinkedListNode node) => new NetworkLinkedListNode(PrevSlot(node.Slot));

        /// <summary>The value at `node`. Throws for a node that is not in the list.</summary>
        public T this[NetworkLinkedListNode node]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ElementCodec.Read<T>(ValueWords(Require(node)), _q, _format);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                NetworkState.Writable(_readOnly);
                ElementCodec.Write(ValueWords(Require(node)), value, _q, _format, keepHysteresis: true);
            }
        }

        /// <summary>Write the value at `node`. The same as assigning through the indexer, which C#
        /// refuses on a view read straight off a property (CS1612).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(NetworkLinkedListNode node, T value)
        {
            NetworkLinkedList<T> self = this;
            self[node] = value;
        }

        /// <summary>Add at the start and return the node. Throws if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkLinkedListNode AddFirst(T item) => Add(item, -1, FirstSlot);

        /// <summary>Add at the end and return the node. Throws if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkLinkedListNode AddLast(T item) => Add(item, LastSlot, -1);

        /// <summary>Add before `node` and return the new node. Throws if full or `node` is not in the list.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkLinkedListNode AddBefore(NetworkLinkedListNode node, T item)
        {
            int slot = Require(node);
            return Add(item, PrevSlot(slot), slot);
        }

        /// <summary>Add after `node` and return the new node. Throws if full or `node` is not in the list.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkLinkedListNode AddAfter(NetworkLinkedListNode node, T item)
        {
            int slot = Require(node);
            return Add(item, slot, NextSlot(slot));
        }

        /// <summary>Add at the end; false if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAddLast(T item, out NetworkLinkedListNode node)
        {
            node = IsFull ? default : AddLast(item);
            return node.Exists;
        }

        /// <summary>Add at the start; false if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAddFirst(T item, out NetworkLinkedListNode node)
        {
            node = IsFull ? default : AddFirst(item);
            return node.Exists;
        }

        private NetworkLinkedListNode Add(T item, int before, int after)
        {
            NetworkState.Writable(_readOnly);
            if (_base == null)
                return default;
            int count = Count;
            if (count >= _cap)
                NetworkState.Full("NetworkLinkedList");

            int slot = _base[3] - 1, used = Used;
            if ((uint)slot < (uint)used && Slot(slot)[1] == Freed)
                _base[3] = Slot(slot)[0];
            else if (used < _cap)
            {
                slot     = used;
                _base[3] = 0;
                _base[4] = used + 1;
            }
            else
                throw new InvalidOperationException("NetworkLinkedList state is corrupted: no slot is free.");

            int* s = Slot(slot);
            s[0] = after + 1;
            s[1] = before + 1;
            ElementCodec.Write(s + 2, item, _q, _format, keepHysteresis: false);
            if (before >= 0)
                Slot(before)[0] = slot + 1;
            else
                _base[1] = slot + 1;
            if (after >= 0)
                Slot(after)[1] = slot + 1;
            else
                _base[2] = slot + 1;
            _base[0] = count + 1;
            return new NetworkLinkedListNode(slot);
        }

        /// <summary>Remove `node`; false if it is not in the list. A node added later may reuse its slot,
        /// so drop every copy of a node you remove.</summary>
        public bool Remove(NetworkLinkedListNode node)
        {
            NetworkState.Writable(_readOnly);
            int slot = node.Slot;
            if (!Live(slot) || Count == 0)
                return false;
            int next = NextSlot(slot), previous = PrevSlot(slot);
            if (previous >= 0)
                Slot(previous)[0] = next + 1;
            else
                _base[1] = next + 1;
            if (next >= 0)
                Slot(next)[1] = previous + 1;
            else
                _base[2] = previous + 1;

            int* s = Slot(slot);
            s[0]     = _base[3];
            s[1]     = Freed;
            _base[3] = slot + 1;
            _base[0] = Count - 1;
            return true;
        }

        /// <summary>Remove the first node whose value equals `item`; false if there is none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Remove(T item)
        {
            NetworkLinkedListNode node = Find(item);
            return node.Exists && Remove(node);
        }

        /// <summary>The first node whose value's bytes equal `item`'s; none if there is no such node.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkLinkedListNode Find(T item)
        {
            Bits<T>.Check();
            T   encoded = ElementCodec.Encode(item, _q, _format);
            int slot    = FirstSlot;
            for (int steps = Count; slot >= 0 && steps > 0; steps--, slot = NextSlot(slot))
                if (ElementCodec.Equal(ValueWords(slot), &encoded, item, _q, _format))
                    return new NetworkLinkedListNode(slot);
            return default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(T item) => Find(item).Exists;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear()
        {
            NetworkState.Writable(_readOnly);
            if (_base != null)
                MemoryAllocation.Clear(_base, Header * 4L);
        }

        /// <summary>Copy the values, first to last, into `to`. Returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<T> to)
        {
            if (to.Length < Count)
                throw new ArgumentException("The destination is too short.", nameof(to));
            int n = 0;
            foreach (T value in this)
                to[n++] = value;
            return n;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Enumerator             GetEnumerator() => new Enumerator(this);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.      GetEnumerator() => GetEnumerator();

        /// <summary>First to last. It takes at most Count steps, so links a peer corrupted cannot
        /// keep it going. Do not add or remove while enumerating.</summary>
        public struct Enumerator : IEnumerator<T>
        {
            private readonly NetworkLinkedList<T> _l;
            private int                           _slot, _left;
            private bool                          _started;
            internal Enumerator(NetworkLinkedList<T> l)
            {
                _l       = l;
                _slot    = -1;
                _left    = l.Count;
                _started = false;
            }

            /// <summary>The node the enumerator is at.</summary>
            public NetworkLinkedListNode Node    { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new NetworkLinkedListNode(_slot); }
            public T                     Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ElementCodec.Read<T>(_l.ValueWords(_slot), _l._q, _l._format); }
            object IEnumerator.          Current => Current;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext()
            {
                _slot    = _left-- <= 0 ? -1 : _started ? _l.NextSlot(_slot) : _l.FirstSlot;
                _started = true;
                return _slot >= 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset()
            {
                _slot    = -1;
                _left    = _l.Count;
                _started = false;
            }

            public void Dispose() { }
        }
    }
}
