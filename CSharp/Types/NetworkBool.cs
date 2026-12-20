using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>A bool stored in a whole word, so a networked bool, an RPC argument or an input field has a fixed size.
    /// It converts to and from <c>bool</c> implicitly.</summary>
    [Serializable]
    public struct NetworkBool : IEquatable<NetworkBool>
    {
        /// <summary>1 for true, 0 for false.</summary>
        public int RawValue;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkBool(bool value) => RawValue = value ? 1 : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ToBool() => RawValue != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator NetworkBool(bool value) => new NetworkBool(value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator bool(NetworkBool value) => value.RawValue != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkBool a, NetworkBool b) => a.ToBool() == b.ToBool();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkBool a, NetworkBool b) => a.ToBool() != b.ToBool();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkBool a, bool b) => a.ToBool() == b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkBool a, bool b) => a.ToBool() != b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(bool a, NetworkBool b) => a == b.ToBool();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(bool a, NetworkBool b) => a != b.ToBool();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool            Equals(NetworkBool other) => ToBool() == other.ToBool();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool   Equals(object obj)        => obj is NetworkBool other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int    GetHashCode()             => ToBool() ? 1 : 0;
        public override string ToString()                => ToBool() ? "True" : "False";
    }
}
