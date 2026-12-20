using System;
using System.Runtime.CompilerServices;
using System.Text;

namespace Netick
{
    /// <summary>UTF-8 for the NetworkString types, which hold a length and room for three bytes per character of
    /// capacity. Bytes past the length are zero, so two equal strings are equal byte for byte.</summary>
    internal static unsafe class Utf8
    {
        public static int Encode(ReadOnlySpan<char> text, byte* to, int units, int capacity, out bool whole)
        {
            byte* one = stackalloc byte[4];
            int n = 0, used = 0;
            whole = true;
            for (int i = 0; i < text.Length;)
            {
                int at   = i;
                int size = Next(text, ref i, one);
                if (used + (i - at) > units)
                {
                    whole = false;
                    break;
                }

                used += i - at;
                for (int k = 0; k < size; k++)
                    to[n++] = one[k];
            }

            MemoryAllocation.Clear(to + n, capacity - n);
            return n;
        }

        private static int Next(ReadOnlySpan<char> text, ref int i, byte* to)
        {
            uint c = text[i++];
            if (c >= 0xD800 && c <= 0xDBFF && i < text.Length && text[i] >= 0xDC00 && text[i] <= 0xDFFF)
                c = 0x10000 + ((c - 0xD800) << 10) + (uint)(text[i++] - 0xDC00);
            else if (c >= 0xD800 && c <= 0xDFFF)
                c = 0xFFFD;

            if (c < 0x80)
            {
                to[0] = (byte)c;
                return 1;
            }

            if (c < 0x800)
            {
                to[0] = (byte)(0xC0 | (c >> 6));
                to[1] = (byte)(0x80 | (c & 0x3F));
                return 2;
            }

            if (c < 0x10000)
            {
                to[0] = (byte)(0xE0 | (c >> 12));
                to[1] = (byte)(0x80 | ((c >> 6) & 0x3F));
                to[2] = (byte)(0x80 | (c & 0x3F));
                return 3;
            }

            to[0] = (byte)(0xF0 | (c >> 18));
            to[1] = (byte)(0x80 | ((c >> 12) & 0x3F));
            to[2] = (byte)(0x80 | ((c >> 6) & 0x3F));
            to[3] = (byte)(0x80 | (c & 0x3F));
            return 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CharCount(byte* from, int length) => length == 0 ? 0 : Encoding.UTF8.GetCharCount(from, length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Decode(byte* from, int length, Span<char> to)
            => length == 0 ? 0 : Encoding.UTF8.GetChars(new ReadOnlySpan<byte>(from, length), to);

        public static string ToString(byte* from, int length) => length == 0 ? string.Empty : Encoding.UTF8.GetString(from, length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Same(byte* a, int aLength, byte* b, int bLength)
            => aLength == bLength && MemoryAllocation.Equal(a, b, aLength);

        public static bool Same(byte* from, int length, ReadOnlySpan<char> text)
        {
            byte* one = stackalloc byte[4];
            int   n   = 0;
            for (int i = 0; i < text.Length;)
            {
                int size = Next(text, ref i, one);
                if (n + size > length)
                    return false;
                for (int k = 0; k < size; k++)
                    if (from[n++] != one[k])
                        return false;
            }

            return n == length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Hash(byte* from, int length)
        {
            return (int)Fnv1a.Hash32(from, length);
        }
    }

    /// <summary>A string of up to 8 characters, held in the value itself: usable as a networked property, a collection
    /// element, a dictionary key or an RPC argument.
    ///
    /// <para>Characters are counted as a C# string counts them (an emoji is two), in any script, and only the bytes the
    /// text uses change on the wire. Text that does not fit is cut at a whole character.</para></summary>
    public unsafe struct NetworkString8 : IEquatable<NetworkString8>
    {
        /// <summary>Characters it can hold, counted as a C# string counts them: an emoji is two.</summary>
        public const int Capacity = 8;

        private const int  MaxBytes = 3 * Capacity;
        private int        _length;
        private fixed byte _utf8[MaxBytes];

        public NetworkString8(string value) : this(value.AsSpan()) { }

        public NetworkString8(ReadOnlySpan<char> value)
        {
            this = default;
            Set(value);
        }

        /// <summary>Characters the text holds, as <see cref="string.Length"/> counts them.</summary>
        public int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                fixed (byte* p = _utf8)
                    return Utf8.CharCount(p, ByteCount);
            }
        }

        /// <summary>Bytes of UTF-8 held.</summary>
        public int  ByteCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Clamp(_length, 0, MaxBytes); }   // may be a replicated word: kept in range
        public bool IsEmpty   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ByteCount == 0; }

        /// <summary>Replace the text. False when it did not fit and was cut at a whole character.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Set(ReadOnlySpan<char> value)
        {
            fixed (byte* p = _utf8)
            {
                _length = Utf8.Encode(value, p, Capacity, MaxBytes, out bool whole);
                return whole;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => this = default;

        /// <summary>Decode into `to` without making a string; returns the chars written. Throws if
        /// `to` is shorter than <see cref="Length"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<char> to)
        {
            fixed (byte* p = _utf8)
                return Utf8.Decode(p, ByteCount, to);
        }

        /// <summary>Copy the UTF-8 bytes into `to`; returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyUtf8To(Span<byte> to)
        {
            fixed (byte* p = _utf8)
                new ReadOnlySpan<byte>(p, ByteCount).CopyTo(to);
            return ByteCount;
        }

        /// <summary>The text as a new string. This allocates; compare with <see cref="Equals(ReadOnlySpan{char})"/>
        /// or read with <see cref="CopyTo"/> to avoid it.</summary>
        public override string ToString()
        {
            fixed (byte* p = _utf8)
                return Utf8.ToString(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(NetworkString8 other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other._utf8, other.ByteCount);
        }

        /// <summary>True when the text equals `other`. Makes no string.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ReadOnlySpan<char> other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(string other) => other != null && Equals(other.AsSpan());
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)   => obj is NetworkString8 other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            fixed (byte* p = _utf8)
                return Utf8.Hash(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString8 a, NetworkString8 b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString8 a, NetworkString8 b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString8 a, string b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString8 a, string b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(string a, NetworkString8 b) => b.Equals(a);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(string a, NetworkString8 b) => !b.Equals(a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NetworkString8(string value) => new NetworkString8(value);
        /// <summary>The text as a string; makes one each time.</summary>
        public static implicit operator string(NetworkString8 value) => value.ToString();
    }

    /// <summary>A string of up to 16 characters, held in the value itself: usable as a networked property, a collection
    /// element, a dictionary key or an RPC argument.
    ///
    /// <para>Characters are counted as a C# string counts them (an emoji is two), in any script, and only the bytes the
    /// text uses change on the wire. Text that does not fit is cut at a whole character.</para></summary>
    public unsafe struct NetworkString16 : IEquatable<NetworkString16>
    {
        /// <summary>Characters it can hold, counted as a C# string counts them: an emoji is two.</summary>
        public const int Capacity = 16;

        private const int  MaxBytes = 3 * Capacity;
        private int        _length;
        private fixed byte _utf8[MaxBytes];

        public NetworkString16(string value) : this(value.AsSpan()) { }

        public NetworkString16(ReadOnlySpan<char> value)
        {
            this = default;
            Set(value);
        }

        /// <summary>Characters the text holds, as <see cref="string.Length"/> counts them.</summary>
        public int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                fixed (byte* p = _utf8)
                    return Utf8.CharCount(p, ByteCount);
            }
        }

        /// <summary>Bytes of UTF-8 held.</summary>
        public int  ByteCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Clamp(_length, 0, MaxBytes); }   // may be a replicated word: kept in range
        public bool IsEmpty   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ByteCount == 0; }

        /// <summary>Replace the text. False when it did not fit and was cut at a whole character.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Set(ReadOnlySpan<char> value)
        {
            fixed (byte* p = _utf8)
            {
                _length = Utf8.Encode(value, p, Capacity, MaxBytes, out bool whole);
                return whole;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => this = default;

        /// <summary>Decode into `to` without making a string; returns the chars written. Throws if
        /// `to` is shorter than <see cref="Length"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<char> to)
        {
            fixed (byte* p = _utf8)
                return Utf8.Decode(p, ByteCount, to);
        }

        /// <summary>Copy the UTF-8 bytes into `to`; returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyUtf8To(Span<byte> to)
        {
            fixed (byte* p = _utf8)
                new ReadOnlySpan<byte>(p, ByteCount).CopyTo(to);
            return ByteCount;
        }

        /// <summary>The text as a new string. This allocates; compare with <see cref="Equals(ReadOnlySpan{char})"/>
        /// or read with <see cref="CopyTo"/> to avoid it.</summary>
        public override string ToString()
        {
            fixed (byte* p = _utf8)
                return Utf8.ToString(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(NetworkString16 other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other._utf8, other.ByteCount);
        }

        /// <summary>True when the text equals `other`. Makes no string.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ReadOnlySpan<char> other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(string other) => other != null && Equals(other.AsSpan());
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)   => obj is NetworkString16 other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            fixed (byte* p = _utf8)
                return Utf8.Hash(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString16 a, NetworkString16 b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString16 a, NetworkString16 b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString16 a, string b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString16 a, string b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(string a, NetworkString16 b) => b.Equals(a);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(string a, NetworkString16 b) => !b.Equals(a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NetworkString16(string value) => new NetworkString16(value);
        /// <summary>The text as a string; makes one each time.</summary>
        public static implicit operator string(NetworkString16 value) => value.ToString();
    }

    /// <summary>A string of up to 32 characters, held in the value itself: usable as a networked property, a collection
    /// element, a dictionary key or an RPC argument.
    ///
    /// <para>Characters are counted as a C# string counts them (an emoji is two), in any script, and only the bytes the
    /// text uses change on the wire. Text that does not fit is cut at a whole character.</para></summary>
    public unsafe struct NetworkString32 : IEquatable<NetworkString32>
    {
        /// <summary>Characters it can hold, counted as a C# string counts them: an emoji is two.</summary>
        public const int Capacity = 32;

        private const int  MaxBytes = 3 * Capacity;
        private int        _length;
        private fixed byte _utf8[MaxBytes];

        public NetworkString32(string value) : this(value.AsSpan()) { }

        public NetworkString32(ReadOnlySpan<char> value)
        {
            this = default;
            Set(value);
        }

        /// <summary>Characters the text holds, as <see cref="string.Length"/> counts them.</summary>
        public int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                fixed (byte* p = _utf8)
                    return Utf8.CharCount(p, ByteCount);
            }
        }

        /// <summary>Bytes of UTF-8 held.</summary>
        public int  ByteCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Clamp(_length, 0, MaxBytes); }   // may be a replicated word: kept in range
        public bool IsEmpty   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ByteCount == 0; }

        /// <summary>Replace the text. False when it did not fit and was cut at a whole character.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Set(ReadOnlySpan<char> value)
        {
            fixed (byte* p = _utf8)
            {
                _length = Utf8.Encode(value, p, Capacity, MaxBytes, out bool whole);
                return whole;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => this = default;

        /// <summary>Decode into `to` without making a string; returns the chars written. Throws if
        /// `to` is shorter than <see cref="Length"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<char> to)
        {
            fixed (byte* p = _utf8)
                return Utf8.Decode(p, ByteCount, to);
        }

        /// <summary>Copy the UTF-8 bytes into `to`; returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyUtf8To(Span<byte> to)
        {
            fixed (byte* p = _utf8)
                new ReadOnlySpan<byte>(p, ByteCount).CopyTo(to);
            return ByteCount;
        }

        /// <summary>The text as a new string. This allocates; compare with <see cref="Equals(ReadOnlySpan{char})"/>
        /// or read with <see cref="CopyTo"/> to avoid it.</summary>
        public override string ToString()
        {
            fixed (byte* p = _utf8)
                return Utf8.ToString(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(NetworkString32 other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other._utf8, other.ByteCount);
        }

        /// <summary>True when the text equals `other`. Makes no string.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ReadOnlySpan<char> other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(string other) => other != null && Equals(other.AsSpan());
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)   => obj is NetworkString32 other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            fixed (byte* p = _utf8)
                return Utf8.Hash(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString32 a, NetworkString32 b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString32 a, NetworkString32 b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString32 a, string b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString32 a, string b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(string a, NetworkString32 b) => b.Equals(a);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(string a, NetworkString32 b) => !b.Equals(a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NetworkString32(string value) => new NetworkString32(value);
        /// <summary>The text as a string; makes one each time.</summary>
        public static implicit operator string(NetworkString32 value) => value.ToString();
    }

    /// <summary>A string of up to 64 characters, held in the value itself: usable as a networked property, a collection
    /// element, a dictionary key or an RPC argument.
    ///
    /// <para>Characters are counted as a C# string counts them (an emoji is two), in any script, and only the bytes the
    /// text uses change on the wire. Text that does not fit is cut at a whole character.</para></summary>
    public unsafe struct NetworkString64 : IEquatable<NetworkString64>
    {
        /// <summary>Characters it can hold, counted as a C# string counts them: an emoji is two.</summary>
        public const int Capacity = 64;

        private const int  MaxBytes = 3 * Capacity;
        private int        _length;
        private fixed byte _utf8[MaxBytes];

        public NetworkString64(string value) : this(value.AsSpan()) { }

        public NetworkString64(ReadOnlySpan<char> value)
        {
            this = default;
            Set(value);
        }

        /// <summary>Characters the text holds, as <see cref="string.Length"/> counts them.</summary>
        public int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                fixed (byte* p = _utf8)
                    return Utf8.CharCount(p, ByteCount);
            }
        }

        /// <summary>Bytes of UTF-8 held.</summary>
        public int  ByteCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Clamp(_length, 0, MaxBytes); }   // may be a replicated word: kept in range
        public bool IsEmpty   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ByteCount == 0; }

        /// <summary>Replace the text. False when it did not fit and was cut at a whole character.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Set(ReadOnlySpan<char> value)
        {
            fixed (byte* p = _utf8)
            {
                _length = Utf8.Encode(value, p, Capacity, MaxBytes, out bool whole);
                return whole;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => this = default;

        /// <summary>Decode into `to` without making a string; returns the chars written. Throws if
        /// `to` is shorter than <see cref="Length"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<char> to)
        {
            fixed (byte* p = _utf8)
                return Utf8.Decode(p, ByteCount, to);
        }

        /// <summary>Copy the UTF-8 bytes into `to`; returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyUtf8To(Span<byte> to)
        {
            fixed (byte* p = _utf8)
                new ReadOnlySpan<byte>(p, ByteCount).CopyTo(to);
            return ByteCount;
        }

        /// <summary>The text as a new string. This allocates; compare with <see cref="Equals(ReadOnlySpan{char})"/>
        /// or read with <see cref="CopyTo"/> to avoid it.</summary>
        public override string ToString()
        {
            fixed (byte* p = _utf8)
                return Utf8.ToString(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(NetworkString64 other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other._utf8, other.ByteCount);
        }

        /// <summary>True when the text equals `other`. Makes no string.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ReadOnlySpan<char> other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(string other) => other != null && Equals(other.AsSpan());
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)   => obj is NetworkString64 other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            fixed (byte* p = _utf8)
                return Utf8.Hash(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString64 a, NetworkString64 b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString64 a, NetworkString64 b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString64 a, string b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString64 a, string b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(string a, NetworkString64 b) => b.Equals(a);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(string a, NetworkString64 b) => !b.Equals(a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NetworkString64(string value) => new NetworkString64(value);
        /// <summary>The text as a string; makes one each time.</summary>
        public static implicit operator string(NetworkString64 value) => value.ToString();
    }

    /// <summary>A string of up to 128 characters, held in the value itself: usable as a networked property, a
    /// collection element, a dictionary key or an RPC argument.
    ///
    /// <para>Characters are counted as a C# string counts them (an emoji is two), in any script, and only the bytes the
    /// text uses change on the wire. Text that does not fit is cut at a whole character.</para></summary>
    public unsafe struct NetworkString128 : IEquatable<NetworkString128>
    {
        /// <summary>Characters it can hold, counted as a C# string counts them: an emoji is two.</summary>
        public const int Capacity = 128;

        private const int  MaxBytes = 3 * Capacity;
        private int        _length;
        private fixed byte _utf8[MaxBytes];

        public NetworkString128(string value) : this(value.AsSpan()) { }

        public NetworkString128(ReadOnlySpan<char> value)
        {
            this = default;
            Set(value);
        }

        /// <summary>Characters the text holds, as <see cref="string.Length"/> counts them.</summary>
        public int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                fixed (byte* p = _utf8)
                    return Utf8.CharCount(p, ByteCount);
            }
        }

        /// <summary>Bytes of UTF-8 held.</summary>
        public int  ByteCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Clamp(_length, 0, MaxBytes); }   // may be a replicated word: kept in range
        public bool IsEmpty   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ByteCount == 0; }

        /// <summary>Replace the text. False when it did not fit and was cut at a whole character.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Set(ReadOnlySpan<char> value)
        {
            fixed (byte* p = _utf8)
            {
                _length = Utf8.Encode(value, p, Capacity, MaxBytes, out bool whole);
                return whole;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => this = default;

        /// <summary>Decode into `to` without making a string; returns the chars written. Throws if
        /// `to` is shorter than <see cref="Length"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<char> to)
        {
            fixed (byte* p = _utf8)
                return Utf8.Decode(p, ByteCount, to);
        }

        /// <summary>Copy the UTF-8 bytes into `to`; returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyUtf8To(Span<byte> to)
        {
            fixed (byte* p = _utf8)
                new ReadOnlySpan<byte>(p, ByteCount).CopyTo(to);
            return ByteCount;
        }

        /// <summary>The text as a new string. This allocates; compare with <see cref="Equals(ReadOnlySpan{char})"/>
        /// or read with <see cref="CopyTo"/> to avoid it.</summary>
        public override string ToString()
        {
            fixed (byte* p = _utf8)
                return Utf8.ToString(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(NetworkString128 other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other._utf8, other.ByteCount);
        }

        /// <summary>True when the text equals `other`. Makes no string.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ReadOnlySpan<char> other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(string other) => other != null && Equals(other.AsSpan());
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)   => obj is NetworkString128 other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            fixed (byte* p = _utf8)
                return Utf8.Hash(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString128 a, NetworkString128 b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString128 a, NetworkString128 b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString128 a, string b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString128 a, string b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(string a, NetworkString128 b) => b.Equals(a);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(string a, NetworkString128 b) => !b.Equals(a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NetworkString128(string value) => new NetworkString128(value);
        /// <summary>The text as a string; makes one each time.</summary>
        public static implicit operator string(NetworkString128 value) => value.ToString();
    }

    /// <summary>A string of up to 256 characters, held in the value itself: usable as a networked property, a
    /// collection element, a dictionary key or an RPC argument.
    ///
    /// <para>Characters are counted as a C# string counts them (an emoji is two), in any script, and only the bytes the
    /// text uses change on the wire. Text that does not fit is cut at a whole character.</para></summary>
    public unsafe struct NetworkString256 : IEquatable<NetworkString256>
    {
        /// <summary>Characters it can hold, counted as a C# string counts them: an emoji is two.</summary>
        public const int Capacity = 256;

        private const int  MaxBytes = 3 * Capacity;
        private int        _length;
        private fixed byte _utf8[MaxBytes];

        public NetworkString256(string value) : this(value.AsSpan()) { }

        public NetworkString256(ReadOnlySpan<char> value)
        {
            this = default;
            Set(value);
        }

        /// <summary>Characters the text holds, as <see cref="string.Length"/> counts them.</summary>
        public int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                fixed (byte* p = _utf8)
                    return Utf8.CharCount(p, ByteCount);
            }
        }

        /// <summary>Bytes of UTF-8 held.</summary>
        public int  ByteCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Clamp(_length, 0, MaxBytes); }   // may be a replicated word: kept in range
        public bool IsEmpty   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ByteCount == 0; }

        /// <summary>Replace the text. False when it did not fit and was cut at a whole character.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Set(ReadOnlySpan<char> value)
        {
            fixed (byte* p = _utf8)
            {
                _length = Utf8.Encode(value, p, Capacity, MaxBytes, out bool whole);
                return whole;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => this = default;

        /// <summary>Decode into `to` without making a string; returns the chars written. Throws if
        /// `to` is shorter than <see cref="Length"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyTo(Span<char> to)
        {
            fixed (byte* p = _utf8)
                return Utf8.Decode(p, ByteCount, to);
        }

        /// <summary>Copy the UTF-8 bytes into `to`; returns how many.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CopyUtf8To(Span<byte> to)
        {
            fixed (byte* p = _utf8)
                new ReadOnlySpan<byte>(p, ByteCount).CopyTo(to);
            return ByteCount;
        }

        /// <summary>The text as a new string. This allocates; compare with <see cref="Equals(ReadOnlySpan{char})"/>
        /// or read with <see cref="CopyTo"/> to avoid it.</summary>
        public override string ToString()
        {
            fixed (byte* p = _utf8)
                return Utf8.ToString(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(NetworkString256 other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other._utf8, other.ByteCount);
        }

        /// <summary>True when the text equals `other`. Makes no string.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(ReadOnlySpan<char> other)
        {
            fixed (byte* p = _utf8)
                return Utf8.Same(p, ByteCount, other);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(string other) => other != null && Equals(other.AsSpan());
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)   => obj is NetworkString256 other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            fixed (byte* p = _utf8)
                return Utf8.Hash(p, ByteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString256 a, NetworkString256 b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString256 a, NetworkString256 b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkString256 a, string b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkString256 a, string b) => !a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(string a, NetworkString256 b) => b.Equals(a);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(string a, NetworkString256 b) => !b.Equals(a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NetworkString256(string value) => new NetworkString256(value);
        /// <summary>The text as a string; makes one each time.</summary>
        public static implicit operator string(NetworkString256 value) => value.ToString();
    }
}
