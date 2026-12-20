using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>A growable block of unmanaged bytes, for a buffer that would otherwise be a managed array: the garbage
    /// collector never sees it. It is a struct that owns memory: keep it in a field or a collection, never copy it (two
    /// copies would free it twice), and call <see cref="Free"/> once.</summary>
    public unsafe struct NativeBytes
    {
        private byte* _ptr;
        private int   _length, _capacity;

        public byte* Ptr      { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _ptr; }
        public int   Length   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _length; }
        public int   Capacity { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _capacity; }

        /// <summary>The bytes held.</summary>
        public Span<byte> Span { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new Span<byte>(_ptr, _length); }

        /// <summary>Make room for at least <paramref name="capacity"/> bytes, keeping what is held.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reserve(int capacity)
        {
            if (capacity <= _capacity)
                return;
            long grow = (long)_capacity + _capacity / 2;
            int  size = (int)Math.Min(int.MaxValue, Math.Max(capacity, Math.Max(64L, grow)));
            _ptr      = (byte*)MemoryAllocation.Realloc(_ptr, _capacity, size);
            _capacity = size;
        }

        /// <summary>Hold exactly <paramref name="length"/> bytes and return them. Bytes beyond what was
        /// held are not cleared.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<byte> Resize(int length)
        {
            if (length < 0)
                throw new ArgumentOutOfRangeException(nameof(length));
            Reserve(length);
            _length = length;
            return Span;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => _length = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(ReadOnlySpan<byte> data)
        {
            long need = (long)_length + data.Length;
            if (need > int.MaxValue)
                throw new OverflowException("NativeBytes capacity exceeded.");
            Reserve((int)need);
            data.CopyTo(new Span<byte>(_ptr + _length, data.Length));
            _length = (int)need;
        }

        /// <summary>Hold a copy of <paramref name="data"/> and nothing else.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(ReadOnlySpan<byte> data)
        {
            _length = 0;
            Append(data);
        }

        /// <summary>Move the memory to a new holder; this one is left empty.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NativeBytes Take()
        {
            NativeBytes moved = this;
            this = default;
            return moved;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Free()
        {
            MemoryAllocation.Free(_ptr);
            this = default;
        }
    }
}
