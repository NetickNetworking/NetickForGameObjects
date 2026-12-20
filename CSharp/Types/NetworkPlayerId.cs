using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>The id of a peer in the session: a player, the server, a relay hub or a spectator.
    /// Its default is <see cref="Invalid"/>, so an unset field names no one.</summary>
    public readonly struct NetworkPlayerId : IEquatable<NetworkPlayerId>
    {
        // Holds the id plus one, so the default is Invalid and the core's "no peer" (all bits set) reads as Invalid
        // too.

        private readonly int _raw;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkPlayerId(int id) => _raw = id < 0 || id == int.MaxValue ? 0 : id + 1;

        /// <summary>No peer.</summary>
        public static NetworkPlayerId Invalid { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => default; }

        /// <summary>The viewer of a recording: an RPC sent to it reaches no peer, only the recording this peer makes,
        /// and runs when the recording plays.</summary>
        public static NetworkPlayerId ReplayPlayer { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new(int.MaxValue - 1); }

        /// <summary>The peer index, from 0; -1 when invalid.</summary>
        public int Id { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _raw > 0 ? _raw - 1 : -1; }

        public bool IsValid { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _raw > 0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static implicit operator int(NetworkPlayerId player) => player.Id;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkPlayerId a, NetworkPlayerId b) => a._raw == b._raw;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkPlayerId a, NetworkPlayerId b) => a._raw != b._raw;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool            Equals(NetworkPlayerId other) => _raw == other._raw;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool   Equals(object obj)            => obj is NetworkPlayerId other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int    GetHashCode()                 => _raw;
        public override string ToString()                    => IsValid ? Id.ToString() : "Invalid";

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NetworkPlayerId FromNative(uint peer) => peer <= int.MaxValue - 1 ? new NetworkPlayerId((int)peer) : default;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NetworkPlayerId FromNative(int peer)  => new NetworkPlayerId(peer); // input owners: -1 is none
        internal uint Native { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => IsValid ? (uint)(_raw - 1) : 0xFFFFFFFFu; }
    }
}
