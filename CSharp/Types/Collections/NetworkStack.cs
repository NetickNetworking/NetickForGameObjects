using System;
using System.Runtime.CompilerServices;
using System.Collections;
using System.Collections.Generic;

namespace Netick
{
    /// <summary>A fixed-capacity last-in, first-out stack over an entity's state words that allocates nothing. Copies
    /// are views of the same state: take one per access and do not cache it across frames.</summary>
    [NetworkCollection(1, 0)]
    public unsafe struct NetworkStack<T> : IEnumerable<T> where T : unmanaged
    {
        private const int Header = 1;   // [0]=Count

        private readonly int*            _base;
        private readonly int             _cap;
        private readonly int             _ew;
        private readonly int             _q;
        private readonly bool            _readOnly;
        private readonly QuantizedFormat _format;

        /// <summary>Bytes a NetworkStack of `capacity` T occupies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BytesFor(int capacity) => NetworkState.Bytes(Header + (long)capacity * ((sizeof(T) + 3) / 4));

        internal NetworkStack(int* baseWord, int capacity, bool readOnly = false, int q = 0, QuantizedFormat format = QuantizedFormat.None)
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
        public static NetworkStack<T> ReadOnly(int* words, int capacity, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkStack<T>(words, capacity, readOnly: true, inversePrecision, format);
        }

        /// <summary>A view over words the caller holds and sized with <see cref="BytesFor"/>, such as its own slice of an
        /// entity's state. Null words read as empty, like a view bound before its entity has state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkStack<T> Over(int* words, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
        {
            Element<T>.Check();
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            format = ElementCodec.Validate<T>(inversePrecision, format);
            return new NetworkStack<T>(words, capacity, readOnly, inversePrecision, format);
        }

        /// <summary>Bind a view over the stack stored at the 4-byte-aligned `byteOffset` in state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkStack<T> Bind(NetickWorld world, NetickEntityId entity, int byteOffset, int capacity, bool readOnly = false, int inversePrecision = 0, QuantizedFormat format = QuantizedFormat.None)
            => Over(NetworkState.Bind(world, entity, byteOffset, BytesFor(capacity), ref readOnly), capacity, readOnly, inversePrecision, format);

        public int  Capacity { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _cap; }
        public int  Count    { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _base == null ? 0 : Math.Clamp(_base[0], 0, _cap); }   // a replicated word: kept in range
        public bool IsEmpty  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count == 0; }
        public bool IsFull   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Count >= _cap; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int* ElementWords(int index) => _base + Header + index * _ew;

        /// <summary>Add on top. Throws if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(T item)
        {
            if (!TryPush(item) && _base != null)
                NetworkState.Full("NetworkStack");
        }

        /// <summary>Add on top; false if full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPush(T item)
        {
            NetworkState.Writable(_readOnly);
            int count = Count;
            if (_base == null || count >= _cap)
                return false;
            ElementCodec.Write(ElementWords(count), item, _q, _format, keepHysteresis: false);
            _base[0] = count + 1;
            return true;
        }

        /// <summary>Remove the top. Throws if empty.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Pop()
        {
            if (!TryPop(out T item))
                NetworkState.Empty("NetworkStack");
            return item;
        }

        /// <summary>Remove the top; false if empty.</summary>
        public bool TryPop(out T item)
        {
            NetworkState.Writable(_readOnly);
            int count = Count;
            if (count == 0)
            {
                item = default;
                return false;
            }

            item     = ElementCodec.Read<T>(ElementWords(count - 1), _q, _format);
            _base[0] = count - 1;
            return true;
        }

        /// <summary>The top, without removing it. Throws if empty.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Peek()
        {
            if (!TryPeek(out T item))
                NetworkState.Empty("NetworkStack");
            return item;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPeek(out T item)
        {
            int count = Count;
            item = count == 0 ? default : ElementCodec.Read<T>(ElementWords(count - 1), _q, _format);
            return count != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear()
        {
            NetworkState.Writable(_readOnly);
            if (_base != null)
                _base[0] = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Enumerator             GetEnumerator() => new Enumerator(this);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.      GetEnumerator() => GetEnumerator();

        /// <summary>Top to bottom. Snapshot of Count at creation.</summary>
        public struct Enumerator : IEnumerator<T>
        {
            private readonly NetworkStack<T> _s;
            private readonly int             _count;
            private int                      _i;
            internal Enumerator(NetworkStack<T> s)
            {
                _s     = s;
                _count = s.Count;
                _i     = _count;
            }
            public T           Current { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ElementCodec.Read<T>(_s.ElementWords(_i), _s._q, _s._format); }
            object IEnumerator.Current => Current;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool MoveNext() => --_i >= 0;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset()    => _i = _count;
            public void Dispose() { }
        }
    }
}
