using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>One member's side of its session, for an integration to drive: host migration and its snapshots. It does no I/O
    /// and calls nothing back: the integration reports what happened, calls it at the points the session's course needs, and
    /// carries out what it returns. Its settings are public fields and stay set across sessions.
    ///
    /// <para>A struct that owns memory: keep it in a field or component, never copy it, and call <see cref="Free"/> once.</para></summary>
    public unsafe partial struct NetickSession
    {
        private struct Peer
        {
            public byte Flags;
            public bool Delta;
            public uint Held;
            public int  Next, Count;
        }

        private const byte Unclaimed = 1, Awaited = 2, MovedFrom = 4;

        /// <summary>The session is over: forget it, keeping the memory and settings for the next.</summary>
        public void Clear()
        {
            ClearMigration();
            _peerCount = 0;
        }

        /// <summary>Give back the memory; the settings stay.</summary>
        public void Free()
        {
            Clear();
            FreeMigration();
            _peers.Free();
        }

        private Peer* PeerAt(uint peer)
        {
            if (peer >= (uint)_peerCount)
            {
                int count = (int)peer + 1;
                if (count * sizeof(Peer) > _peers.Length)
                {
                    var was = _peers;
                    _peers = default;
                    _peers.Resize(Math.Max(16, count * 2) * sizeof(Peer)).Clear();
                    new ReadOnlySpan<byte>(was.Ptr, _peerCount * sizeof(Peer)).CopyTo(_peers.Span);
                    was.Free();
                }
                else
                    new Span<byte>(_peers.Ptr + _peerCount * sizeof(Peer), (count - _peerCount) * sizeof(Peer)).Clear();
                _peerCount = count;
            }

            return (Peer*)_peers.Ptr + peer;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Has(uint peer, byte flag) => peer < (uint)_peerCount && (((Peer*)_peers.Ptr)[peer].Flags & flag) != 0;

        private bool Any(byte flag, bool clear = false)
        {
            bool any = false;
            for (int p = 0; p < _peerCount; p++)
            {
                Peer* row = (Peer*)_peers.Ptr + p;
                any |= (row->Flags & flag) != 0;
                if (clear)
                    row->Flags &= (byte)~flag;
            }

            return any;
        }

        private bool Next(byte flag, ref uint from, out uint peer)
        {
            for (; from < (uint)_peerCount; from++)
                if ((((Peer*)_peers.Ptr)[from].Flags & flag) != 0)
                {
                    peer = from++;
                    return true;
                }

            peer = 0;
            return false;
        }
    }
}
