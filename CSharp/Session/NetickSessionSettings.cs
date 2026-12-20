using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>The session's own shared fields.</summary>
    public struct NetickSessionFields
    {
        /// <summary>Any member can take over as host when the host leaves.</summary>
        public bool HostMigration;

        /// <summary>The server sends every player's input on to the clients.</summary>
        public bool ForwardInput;

        /// <summary>The host refuses objects and state its clients author, except their input; so does a member that takes over.</summary>
        public bool Authoritative;

        /// <summary>Seconds between the host's migration snapshots; 0 sends none.</summary>
        public float MigrationSnapshotSeconds;

        /// <summary>Seconds a new host waits for the members to reach it.</summary>
        public float MigrationReconnectSeconds;

        /// <summary>Seconds a client that lost its host waits to reach a new one before it leaves the session.</summary>
        public float MigrationWaitSeconds;

        /// <summary>The session syncs state every this many ticks, from 1 to 255.</summary>
        public int SyncDivisor;
    }

    /// <summary>The settings every member of a session shares, as the bytes a joining member takes in place of its own:
    /// the core's, the session's own fields (<see cref="NetickSessionFields"/>), the input types every member
    /// registers, and any bytes the integration adds for itself.</summary>
    public static class NetickSessionSettings
    {
        // Bytes: the core's part (NkWorldWriteSessionConfig), the session fields, the input stride table, then the
        // integration's bytes.

        public const int MaxInputStrides = 4096;

        private const byte Format     = 5;
        private const byte Migrates   = 1, Forwards = 2, Gates = 4;
        private const int  FixedBytes = 4 + 4 * 4 + 4;   // [format][flags][0][0], three timings, sync divisor, input count

        /// <summary>Bytes of settings with <paramref name="inputStrides"/> stride entries and
        /// <paramref name="extensionBytes"/> of the integration's own.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Bytes(int inputStrides, int extensionBytes) => NetickWorld.SessionConfigBytes + FixedBytes + inputStrides * 8 + extensionBytes;

        /// <summary>Write <paramref name="world"/>'s session: <paramref name="inputStrides"/> holds type and bytes
        /// pairs (<see cref="NetickWorld.RegisterStateStride"/>), <paramref name="extension"/> the integration's
        /// own bytes. False when <paramref name="destination"/> is not <see cref="Bytes"/> long.</summary>
        public static bool Write(Span<byte> destination, NetickWorld world, in NetickSessionFields fields, ReadOnlySpan<int> inputStrides, ReadOnlySpan<byte> extension)
        {
            int count = inputStrides.Length / 2, core = NetickWorld.SessionConfigBytes;
            if ((inputStrides.Length & 1) != 0 || count > MaxInputStrides || destination.Length != Bytes(count, extension.Length) ||
                !world.WriteSessionConfig(destination.Slice(0, core)))
                return false;
            Span<byte> s = destination.Slice(core);
            s[0] = Format;
            s[1] = (byte)((fields.HostMigration ? Migrates : 0) | (fields.ForwardInput ? Forwards : 0) | (fields.Authoritative ? Gates : 0));
            s[2] = s[3] = 0;
            BinaryPrimitives.WriteInt32LittleEndian(s.Slice(4), BitConverter.SingleToInt32Bits(fields.MigrationSnapshotSeconds));
            BinaryPrimitives.WriteInt32LittleEndian(s.Slice(8), BitConverter.SingleToInt32Bits(fields.MigrationReconnectSeconds));
            BinaryPrimitives.WriteInt32LittleEndian(s.Slice(12), BitConverter.SingleToInt32Bits(fields.MigrationWaitSeconds));
            BinaryPrimitives.WriteInt32LittleEndian(s.Slice(16), fields.SyncDivisor);
            BinaryPrimitives.WriteInt32LittleEndian(s.Slice(20), count);
            for (int i = 0; i < inputStrides.Length; i++)
                BinaryPrimitives.WriteInt32LittleEndian(s.Slice(FixedBytes + i * 4), inputStrides[i]);
            extension.CopyTo(s.Slice(FixedBytes + inputStrides.Length * 4));
            return true;
        }

        /// <summary>Read a session's settings: the shared fields, the core's part for
        /// <see cref="NetickWorld.ReadSessionConfig"/>, the input stride table and the integration's bytes. False for
        /// bytes that are not a session's of this format.</summary>
        public static bool TryRead(ReadOnlySpan<byte> settings, out NetickSessionFields fields, out ReadOnlySpan<byte> core, out ReadOnlySpan<byte> inputStrides, out ReadOnlySpan<byte> extension)
        {
            fields       = default;
            core         = default;
            inputStrides = default;
            extension    = default;
            int coreBytes = NetickWorld.SessionConfigBytes;
            if (settings.Length < coreBytes + FixedBytes)
                return false;
            ReadOnlySpan<byte> s       = settings.Slice(coreBytes);
            int                divisor = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(16));
            int                count   = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(20));
            if (s[0] != Format || divisor < 1 || divisor > 255 || count < 0 || count > MaxInputStrides || s.Length < FixedBytes + count * 8)
                return false;
            ReadOnlySpan<byte> table = s.Slice(FixedBytes, count * 8);
            for (int i = 0; i < count; i++)
            {
                int stride = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(i * 8 + 4));
                if (stride < 4 || (stride & 3) != 0)
                    return false;
            }

            fields.HostMigration             = (s[1] & Migrates) != 0;
            fields.ForwardInput              = (s[1] & Forwards) != 0;
            fields.Authoritative             = (s[1] & Gates) != 0;
            fields.MigrationSnapshotSeconds  = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(s.Slice(4)));
            fields.MigrationReconnectSeconds = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(s.Slice(8)));
            fields.MigrationWaitSeconds      = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(s.Slice(12)));
            fields.SyncDivisor               = divisor;
            core                             = settings.Slice(0, coreBytes);
            inputStrides                     = table;
            extension                        = s.Slice(FixedBytes + count * 8);
            return true;
        }

        /// <summary>Entries in an input stride table read by <see cref="TryRead"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int InputStrideCount(ReadOnlySpan<byte> inputStrides) => inputStrides.Length / 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetInputStride(ReadOnlySpan<byte> inputStrides, int index, out int type, out int strideBytes)
        {
            type        = BinaryPrimitives.ReadInt32LittleEndian(inputStrides.Slice(index * 8));
            strideBytes = BinaryPrimitives.ReadInt32LittleEndian(inputStrides.Slice(index * 8 + 4));
        }
    }
}
