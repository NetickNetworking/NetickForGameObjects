using System;
using System.Runtime.CompilerServices;
using System.Collections;
using System.Collections.Generic;

namespace Netick
{
    /// <summary>A fixed-capacity first-in, first-out queue over an entity's state words that allocates nothing. Copies
    /// are views of the same state: take one per access and do not cache it across frames.</summary>
    [NetworkCollection(3, 0)]
    public unsafe struct NetworkQueue<T> : IEnumerable<T> where T : unmanaged
    {
        private const int Header = 3;   // [0]=Count, [1]=Head, [2]=Tail

        private readonly int*            _base;
        private readonly int             _cap;
        private readonly int             _ew;
        private readonly int             _q;
        private readonly bool            _readOnly;
        private readonly QuantizedFormat _format;

        /// <summary>Bytes a NetworkQueue of `capacity` T occupies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BytesFor(int capacity)
            => capacity < 0 ? throw new ArgumentOutOfRangeException(nameof(capacity)) : NetworkState.Bytes(Header + (long)capacity * ((sizeof(T) + 3) / 4));

        internal NetworkQueue(int* baseWord, int capacity, bool readOnly = false, int q = 0, QuantizedFormat format = QuantizedFormat.None)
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
        public static NetworkQueue<T> ReadOnly(int* words, int capacity, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkQueue<T>(words, capacity, readOnly: true, inversePrecision, format);
        }

        /// <summary>A view over words the caller holds and sized with <see cref="BytesFor"/>, such as its own slice of an
        /// entity's state. Null words read as empty, like a view bound before its entity has state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkQueue<T> Over(int* words, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            Element<T>.Check();
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkQueue<T>(words, capacity, readOnly, inversePrecision, format);
        }

        /// <summary>Bind a view over the queue stored at the 4-byte-aligned `byteOffset` in state. Writing is
        /// allowed either way: Step detects state owner changes, while prediction calls
        /// DetectLocalWrites once after proxy writes join. Views stay valid through destruction
        /// callbacks, where writes are never synced, and expire at batch end/pop.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkQueue<T> Bind(NetickWorld world, NetickEntityId entity, int byteOffset, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
            => Over(NetworkState.Bind(world, entity, byteOffset, BytesFor(capacity), ref readOnly), capacity, readOnly, inversePrecision, format);

        public int  Capacity { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _cap; }
        public int  Count    { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _base == null ? 0 : Math.Clamp(_base[0], 0, _cap); }
        public bool IsEmpty  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0; }
        public bool IsFull   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count >= _cap; }

        // Head and Tail are replicated words: whatever a peer wrote there stays inside the ring.
        private int Head { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (int)((uint)_base[1] % (uint)_cap); }
        private int Tail { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (int)((uint)_base[2] % (uint)_cap); }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int* ElementWords(int ring) => _base + Header + ring * _ew;
        /// <summary>Add to the tail. Throws if full.</summary>
        public void Enqueue(T item)
        {
            if (_readOnly)
                throw new InvalidOperationException("This view is read-only.");
            if (_base == null)
                return;
            int count = Count;
            if (count >= _cap)
                throw new InvalidOperationException("NetworkQueue is full.");
            int tail = Tail;
            ElementCodec.Write(ElementWords(tail), item, _q, _format, keepHysteresis: false);
            _base[2] = (tail + 1) % _cap;
            _base[0] = count + 1;
        }

        /// <summary>Remove from the head. Throws if empty.</summary>
        public T Dequeue()
        {
            if (_readOnly)
                throw new InvalidOperationException("This view is read-only.");
            if (_base == null || _base[0] <= 0)
                throw new InvalidOperationException("NetworkQueue is empty.");
            int head = Head;
            T   v    = ElementCodec.Read<T>(ElementWords(head), _q, _format);
            _base[1] = (head + 1) % _cap;
            _base[0] = Count - 1;
            return v;
        }

        /// <summary>Add to the tail; false if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryEnqueue(T item)
        {
            if (_base == null || IsFull)
                return false;
            Enqueue(item);
            return true;
        }

        /// <summary>Remove from the head; false if empty.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryDequeue(out T item)
        {
            bool any = !IsEmpty;
            item = any ? Dequeue() : default;
            return any;
        }

        /// <summary>The head, without removing it; false if empty.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPeek(out T item)
        {
            bool any = !IsEmpty;
            item = any ? ElementCodec.Read<T>(ElementWords(Head), _q, _format) : default;
            return any;
        }

        /// <summary>Peek the head without removing. Throws if empty.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Peek()
        {
            if (_base == null || _base[0] <= 0)
                throw new InvalidOperationException("NetworkQueue is empty.");
            return ElementCodec.Read<T>(ElementWords(Head), _q, _format);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear()
        {
            if (_readOnly)
                throw new InvalidOperationException("This view is read-only.");
            if (_base == null)
                return;
            _base[0] = 0;
            _base[1] = 0;
            _base[2] = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Enumerator             GetEnumerator() => new Enumerator(this);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.      GetEnumerator() => GetEnumerator();

        /// <summary>Front-to-back (head first). Snapshot of Count/Head at creation.</summary>
        public struct Enumerator : IEnumerator<T>
        {
            private readonly NetworkQueue<T> _q;
            private readonly int             _count;
            private int                      _i;
            internal Enumerator(NetworkQueue<T> q)
            {
                _q     = q;
                _count = q.Count;
                _i     = -1;
            }
            public T           Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ElementCodec.Read<T>(_q.ElementWords((_q.Head + _i) % _q._cap), _q._q, _q._format); }
            object IEnumerator.Current => Current;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext() => ++_i < _count;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset()    => _i = -1;
            public void Dispose() { }
        }
    }
}
