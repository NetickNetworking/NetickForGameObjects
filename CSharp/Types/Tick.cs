using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>A simulation tick: ticks count up from 0, one per step of the network loop.
    /// <see cref="Invalid"/> stands for no tick.</summary>
    public readonly struct Tick : IEquatable<Tick>, IComparable<Tick>
    {
        // Its bits are the core's 32-bit tick, so the core's "no tick" reads as Invalid.

        public readonly int Value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Tick(int value) => Value = value;

        /// <summary>No tick: what a query returns when it has none to report.</summary>
        public static Tick Invalid { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new Tick(-1); }

        public bool IsValid { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Value >= 0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Tick operator +(Tick a, int b) => new Tick(a.Value + b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Tick operator -(Tick a, int b) => new Tick(a.Value - b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int operator -(Tick a, Tick b) => a.Value - b.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Tick operator ++(Tick a) => new Tick(a.Value + 1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Tick operator --(Tick a) => new Tick(a.Value - 1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator <(Tick a, Tick b) => a.Value < b.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator >(Tick a, Tick b) => a.Value > b.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator <=(Tick a, Tick b) => a.Value <= b.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator >=(Tick a, Tick b) => a.Value >= b.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(Tick a, Tick b) => a.Value == b.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(Tick a, Tick b) => a.Value != b.Value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator int(Tick tick) => tick.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator Tick(int value) => new Tick(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool            Equals(Tick other)    => Value == other.Value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int             CompareTo(Tick other) => Value.CompareTo(other.Value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool   Equals(object obj)    => obj is Tick other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int    GetHashCode()         => Value;
        public override string ToString()            => Value.ToString();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Tick FromNative(uint tick) => new Tick(unchecked((int)tick));
        internal uint Native { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((uint)Value); }
    }
}
