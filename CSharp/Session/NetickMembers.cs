using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Netick
{
    [Flags]
    public enum NetickMemberFlags
    {
        None      = 0,
        Present   = 1,
        Player    = 2,
        Kicked    = 4,   // the session host removed the member; kept until it joins again
        Spectator = 8    // the member watches: it does not play until the session host clears this
    }

    /// <summary>One row of the member table.</summary>
    public struct NetickMember
    {
        /// <summary>Who the member is across connections; 0 for a row never used.</summary>
        public ulong             Identity;
        public NetickMemberFlags Flags;
        /// <summary>Next occupancy epoch for this peer slot (0 on first occupancy, bumped when it departs).</summary>
        public uint              Epoch;

        /// <summary>The object the member chose to play, by its net id's local index and generation; 0 for none.</summary>
        public uint ChoiceIndex, ChoiceGeneration;

        public bool IsPresent { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Flags & NetickMemberFlags.Present) != 0; }
        public bool IsPlayer  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Flags & (NetickMemberFlags.Present | NetickMemberFlags.Player)) == (NetickMemberFlags.Present | NetickMemberFlags.Player); }
        public bool IsKicked  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Flags & NetickMemberFlags.Kicked) != 0; }

        public bool IsSpectator { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (Flags & (NetickMemberFlags.Present | NetickMemberFlags.Spectator)) == (NetickMemberFlags.Present | NetickMemberFlags.Spectator); }
    }

    /// <summary>The session's member table: an entity the session host is the state owner of, with a row per peer id.
    /// Being ordinary state, it passes to the next host with the rest of the host's state. These helpers read and write
    /// its rows as spans, so any connection logic or ECS system can keep one.</summary>
    public static class NetickMembers
    {
        // A row is [identity low][identity high][flags][chosen object's net id: local index, generation].

        public const int RowWords = 5;

        private const int  Flags     = 2, Choice = 3;
        private const int  FlagMask  = 0xFFFF;
        private const uint EpochMask = 0x7FFu;   // 11-bit occupancy epoch (1..2047 after first departure)

        /// <summary>State bytes of a table for <paramref name="maxPeers"/> peer ids.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int StateBytes(int maxPeers) => maxPeers * RowWords * 4;

        /// <summary>Make the table, on the session host. A default id when the world has no room.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetickEntityId Create(NetickWorld world, int maxPeers, int type) => world.CreateEntity(StateBytes(maxPeers), type, 0);

        /// <summary>The table's rows as <paramref name="world"/> holds them; empty without the table.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ReadOnlySpan<int> Read(NetickWorld world, NetickEntityId table) => MemoryMarshal.Cast<byte, int>(world.State(table));

        /// <summary>The rows to write; empty unless this world is the table's state owner.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<int> Write(NetickWorld world, NetickEntityId table)
            => world.IsValidEntity(table) && world.IsStateOwner(table) ? MemoryMarshal.Cast<byte, int>(world.State(table)) : Span<int>.Empty;

        /// <summary>Peer ids the table has rows for.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Rows(ReadOnlySpan<int> table) => table.Length / RowWords;

        /// <summary><paramref name="peer"/>'s row; a default row when the table has none for it.</summary>
        public static NetickMember Get(ReadOnlySpan<int> table, uint peer)
        {
            if (peer >= (uint)Rows(table))
                return default;
            ReadOnlySpan<int> row = table.Slice((int)peer * RowWords, RowWords);
            return new NetickMember
            {
                Identity         = (uint)row[0] | ((ulong)(uint)row[1] << 32),
                Flags            = (NetickMemberFlags)(row[Flags] & FlagMask),
                Epoch            = ((uint)row[Flags] >> 16) & EpochMask,
                ChoiceIndex      = (uint)row[Choice],
                ChoiceGeneration = (uint)row[Choice + 1]
            };
        }

        /// <summary>Occupancy epoch stored in <paramref name="peer"/>'s row; 0 before its first departure.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint EpochOf(ReadOnlySpan<int> table, uint peer)
            => peer < (uint)Rows(table) ? (((uint)table[(int)peer * RowWords + Flags] >> 16) & EpochMask) : 0u;

        /// <summary>Set who holds <paramref name="peer"/>'s row. A new identity drops the last one's choice.</summary>
        public static void Set(Span<int> table, uint peer, ulong identity, NetickMemberFlags flags)
        {
            if (peer >= (uint)Rows(table))
                return;
            Span<int> row = table.Slice((int)peer * RowWords, RowWords);
            if (((uint)row[0] | ((ulong)(uint)row[1] << 32)) != identity)
                row[Choice] = row[Choice + 1] = 0;
            int  was   = row[Flags];
            uint epoch = ((uint)was >> 16) & EpochMask;
            if ((was & (int)NetickMemberFlags.Present) != 0 && (flags & NetickMemberFlags.Present) == 0)
                epoch = 1u + (epoch % EpochMask);
            row[0]     = (int)(uint)identity;
            row[1]     = (int)(uint)(identity >> 32);
            row[Flags] = ((int)flags & FlagMask) | (int)(epoch << 16);
        }

        /// <summary>The member left. Its identity stays, so it gets the same peer id back if it returns, and so
        /// does a kick, until it joins again.</summary>
        public static void Clear(Span<int> table, uint peer)
        {
            if (peer >= (uint)Rows(table))
                return;
            Span<int> row   = table.Slice((int)peer * RowWords, RowWords);
            int       was   = row[Flags];
            uint      epoch = ((uint)was >> 16) & EpochMask;
            if ((was & (int)NetickMemberFlags.Present) != 0 || epoch == 0)
                epoch = 1u + (epoch % EpochMask);
            row[Flags]  = (was & (int)NetickMemberFlags.Kicked) | (int)(epoch << 16);
            row[Choice] = row[Choice + 1] = 0;
        }

        /// <summary>The object <paramref name="peer"/> plays, by its net id's local index and generation; 0 for none.</summary>
        public static void SetChoice(Span<int> table, uint peer, uint index, uint generation)
        {
            if (peer >= (uint)Rows(table))
                return;
            table[(int)peer * RowWords + Choice]     = (int)index;
            table[(int)peer * RowWords + Choice + 1] = (int)generation;
        }

        /// <summary>A peer id for a member asking for one: the id its identity had before if that is free, else the
        /// lowest never used, else the lowest free one; 0 when none is. Peer id 0 and <paramref name="self"/> are
        /// never given, nor any id <paramref name="connected"/> marks nonzero.</summary>
        public static uint FreePeerId(ReadOnlySpan<int> table, ulong identity, uint self, ReadOnlySpan<byte> connected)
        {
            uint fresh = 0, used = 0;
            int rows = Math.Max(Rows(table), connected.Length);
            for (uint p = 1; p < (uint)rows; p++)
            {
                if (p == self || (p < (uint)connected.Length && connected[(int)p] != 0))
                    continue;
                NetickMember row = Get(table, p);
                if (row.IsPresent)
                    continue;
                if (identity != 0 && row.Identity == identity)
                    return p;
                if (row.Identity == 0 && fresh == 0)
                    fresh = p;
                else if (row.Identity != 0 && used == 0)
                    used = p;
            }

            return fresh != 0 ? fresh : used;
        }
    }
}
