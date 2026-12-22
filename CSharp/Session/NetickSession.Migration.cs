using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Netick
{
    // Host migration: the session host's snapshots to its members, and a migration's course on each member that remains.
    public unsafe partial struct NetickSession
    {
        // A snapshot goes out in parts, in order on the reliable stream: [0][0][SnapshotPartKind][0] [id] [image length]
        // [index, 2] [count, 2] [the id it is a difference from, 0 if whole], little-endian, then its slice of the encoded
        // snapshot. The two zero bytes tell a part from an RPC batch.

        /// <summary>The kind of the reliable messages that carry snapshots: their third byte, after two zero bytes. The
        /// integration's own messages on that stream use other kinds.</summary>
        public const byte SnapshotPartKind = 1;

        internal const int SnapshotHeader = 20;

        /// <summary>Seconds between the session host's snapshots, so a successor recovers what it never received; first whole,
        /// then differences. 0 sends none.</summary>
        public float MigrationSnapshotSeconds;

        /// <summary>Host-client: seconds a new host waits for members to reconnect; later ones count as having left.
        /// Non-positive waits for ever.</summary>
        public float MigrationReconnectSeconds;

        /// <summary>Host-client: seconds a client that lost its host waits to reach a new one. Non-positive waits for ever.</summary>
        public float MigrationWaitSeconds;

        // Every instance field of the struct is declared in this part: C# orders a partial struct's fields only within one part.
        private NativeBytes             _peers;    // Peer[_peerCount]
        private int                     _peerCount;
        private MigrationSnapshotWriter _writer;
        private MigrationSnapshotReader _reader;
        private NativeBytes             _build;
        private NativeBytes             _part;
        private uint                    _buildId, _buildPrevious, _buildHost;
        private int                     _buildLength, _buildCount, _buildNext;          // _buildNext: one plus the index due next; 0 while none is
        private double                  _snapshotDue, _hostWaitUntil, _awaitedUntil;   // _awaitedUntil: 0 while no member is awaited
        private bool                    _snapshotBusy;
        private bool                    _migrating, _becameHost, _followingMoved;

        /// <summary>The host left and no new one has taken over yet.</summary>
        public bool IsMigratingHost { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _migrating; }

        /// <summary>How the host was lost, for a client that gives up waiting for a new one.</summary>
        public NetickDisconnectReason HostLostReason { get; private set; }

        /// <summary>A complete snapshot from the host is held for a migration.</summary>
        public bool HasMigrationSnapshot { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reader.HasSnapshot; }

        /// <summary>On the session host: the size in bytes of the last snapshot sent to a member that held the one before it. 0 until
        /// one was.</summary>
        public int MigrationSnapshotBytes { get; private set; }

        /// <summary>On the session host: the size in bytes of the last snapshot sent whole, as a member's first one is. 0 until one
        /// was.</summary>
        public int MigrationSnapshotFullBytes { get; private set; }

        /// <summary>Each frame on the session host: take a snapshot when one is due and the last is out, and send each member what
        /// of it the reliable window takes, in messages of up to <paramref name="messageBytes"/>.</summary>
        public void SendMigrationSnapshot(NetickWorld world, ref NetickConnections connections, double now, int messageBytes)
        {
            if (connections.Count == 0)
                return;
            if (!_snapshotBusy && MigrationSnapshotSeconds > 0f && now >= _snapshotDue)
                TakeSnapshot(world, ref connections, now, messageBytes);
            if (!_snapshotBusy)
                return;
            _snapshotBusy = false;
            int cursor = 0;
            while (connections.NextConnection(ref cursor, out _, out uint peer, out long conn))
            {
                Peer* p = PeerAt(peer);
                if (p->Next >= p->Count)
                    continue;
                ReadOnlySpan<byte> data = p->Delta ? _writer.Delta : _writer.Full;
                while (p->Next < p->Count && SendPart(world, conn, peer, p, data, messageBytes))
                    p->Next++;
                // Queued whole it arrives whole, and in order: the member will hold it.
                p->Held       = p->Next >= p->Count ? _writer.Id : p->Held;
                _snapshotBusy |= p->Next < p->Count;
            }
        }

        /// <summary>A member's connection closed: what it held is forgotten, and a snapshot to it starts again whole.</summary>
        public void ForgetMember(uint peer)
        {
            if (peer >= (uint)_peerCount)
                return;
            Peer* p = (Peer*)_peers.Ptr + peer;
            (p->Held, p->Next, p->Count, p->Delta) = (0, 0, 0, false);
        }

        /// <summary>On a member: a reliable message of kind <see cref="SnapshotPartKind"/> from <paramref name="host"/>. Parts arrive
        /// in order. False when a whole snapshot arrived that could not be read.</summary>
        public bool ReceiveMigrationSnapshotPart(uint host, ReadOnlySpan<byte> message)
        {
            if (message.Length < SnapshotHeader || message[0] != 0 || message[1] != 0 || message[2] != SnapshotPartKind)
                return true;
            uint               id          = BinaryPrimitives.ReadUInt32LittleEndian(message.Slice(4));
            int                imageLength = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(8));
            int                index       = BinaryPrimitives.ReadUInt16LittleEndian(message.Slice(12));
            int                count       = BinaryPrimitives.ReadUInt16LittleEndian(message.Slice(14));
            ReadOnlySpan<byte> slice       = message.Slice(SnapshotHeader);
            if (count <= 0 || index >= count || imageLength <= 0 || imageLength > MigrationSnapshotReader.MaxImageBytes)
            {
                _buildNext = 0;
                return false;
            }

            if (index == 0)
            {
                long est = (long)slice.Length * count;
                if (est > MigrationSnapshotReader.MaxImageBytes)
                {
                    _buildNext = 0;
                    return false;
                }

                _build.Clear();
                _build.Reserve((int)est);
                (_buildId, _buildLength, _buildCount, _buildNext) = (id, imageLength, count, 1);
                (_buildPrevious, _buildHost)                      = (BinaryPrimitives.ReadUInt32LittleEndian(message.Slice(16)), host);
            }
            else if (host != _buildHost)
                return true;
            else if (index + 1 != _buildNext || id != _buildId || count != _buildCount)
            {
                _buildNext = 0;
                return true;
            }

            if ((long)_build.Length + slice.Length > MigrationSnapshotReader.MaxImageBytes)
            {
                _buildNext = 0;
                return false;
            }

            _build.Append(slice);
            if (++_buildNext <= _buildCount)
                return true;
            _buildNext = 0;
            bool accepted = _reader.Accept(NetworkPlayerId.FromNative(host), _buildId, _buildPrevious, _buildLength, _build.Span);
            if (accepted)
                ClaimedBy(host);
            return accepted;
        }

        // The game or its lobby names the successor. Every remaining member calls BeginHostMigration, closes its connections to the
        // lost host, then FollowNewHost, or on the successor TakeOver and TookOver; TakeBecameHost tells when it is done.

        /// <summary>The host is gone and a migration may follow: true the first time, however the loss was learnt, so the game is
        /// told once. A client (<paramref name="waits"/>) gives up after <see cref="MigrationWaitSeconds"/>.</summary>
        public bool BeginHostMigration(NetickDisconnectReason reason, double now, bool waits)
        {
            if (_migrating)
                return false;
            (_migrating, HostLostReason) = (true, reason);
            _hostWaitUntil               = waits && MigrationWaitSeconds > 0f ? now + MigrationWaitSeconds : double.PositiveInfinity;
            return true;
        }

        /// <summary>A new host took over: true if a migration was under way.</summary>
        public bool EndHostMigration()
        {
            bool was = _migrating;
            _migrating = false;
            if (_followingMoved)
            {
                Any(Unclaimed, clear: true);
                _followingMoved = false;
            }

            return was;
        }

        /// <summary>A client that reached no new host within <see cref="MigrationWaitSeconds"/>: true once, ending the migration; the
        /// session is over.</summary>
        public bool HostWaitExpired(double now)
        {
            if (!_migrating || now < _hostWaitUntil)
                return false;
            (_migrating, _followingMoved) = (false, false);
            return true;
        }

        /// <summary>A member that does not take over: <paramref name="lostHost"/>'s objects pass on without it, all of them when the
        /// host <paramref name="moved"/> (host-client), whatever their leave policy. They stay unclaimed here, for a successor that
        /// leaves before taking over.</summary>
        public void FollowNewHost(NetickWorld world, uint lostHost, bool moved)
        {
            PeerAt(lostHost)->Flags |= Unclaimed;
            _followingMoved         |= moved;
            world.ApplyPeerLeave(NetworkPlayerId.FromNative(lostHost), adopt: false, transferAll: moved);
        }

        /// <summary>A live peer took over as session host: every previously unclaimed host has been claimed, unless
        /// <paramref name="host"/> is itself still unclaimed.</summary>
        public void ClaimedBy(uint host)
        {
            if (Has(host, Unclaimed))
                return;
            Any(Unclaimed, clear: true);
            _followingMoved = false;
        }

        /// <summary><paramref name="peer"/> is live again in the session and no longer an unclaimed departed host.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClearUnclaimed(uint peer)
        {
            if (peer < (uint)_peerCount)
                ((Peer*)_peers.Ptr)[peer].Flags &= unchecked((byte)~Unclaimed);
        }

        /// <summary>The successor takes over from <paramref name="lostHost"/> and from any host before it nobody took over from: the
        /// snapshot fills in what this world never received, then it adopts their objects. A host that <paramref name="moved"/>
        /// passes all of them, and its player stays until <see cref="TakeBecameHost"/>. A valid <paramref name="hostTick"/>, where
        /// the host's timeline is now, is the tick this world goes on from, so the ticks the host stored keep their meaning.
        /// Returns how many snapshots could not be applied.</summary>
        public int TakeOver(NetickWorld world, uint lostHost, bool moved, Tick hostTick)
        {
            if (hostTick.IsValid)
                world.SetTick(hostTick);   // before anything is adopted: what this world authors from now on is on the host's ticks
            _followingMoved         = false;
            PeerAt(lostHost)->Flags |= Unclaimed;
            int  failed = 0;
            uint from   = 0;
            while (Next(Unclaimed, ref from, out uint peer))
            {
                var id = NetworkPlayerId.FromNative(peer);
                if (_reader.Backfill(world, id) < 0)
                    failed++;
                world.ApplyPeerLeave(id, adopt: true, transferAll: moved, stateOnly: moved);
            }

            _reader.Clear();
            _buildNext = 0;
            return failed;
        }

        /// <summary>After <see cref="TakeOver"/>, once the successor holds the member table: the hosts it took over from leave it, at
        /// <see cref="TakeBecameHost"/> when they <paramref name="moved"/>, and a host-client successor waits
        /// <see cref="MigrationReconnectSeconds"/> for the table's other members to reconnect.</summary>
        public void TookOver(NetickWorld world, NetickEntityId members, ref NetickConnections connections, uint self, bool moved, double now)
        {
            uint from = 0;
            while (Next(Unclaimed, ref from, out uint peer))
            {
                Peer* p = (Peer*)_peers.Ptr + peer;
                p->Flags &= unchecked((byte)~Unclaimed);
                if (moved)
                    p->Flags |= MovedFrom;
                else
                    NetickMembers.Clear(NetickMembers.Write(world, members), peer);
            }

            if (moved)
                AwaitMembers(world, members, ref connections, self, now);
            _becameHost = true;
        }

        /// <summary>Once what the successor took over is bound to the game: true once after <see cref="TookOver"/>. Then make each
        /// <see cref="NextMovedFrom"/> leave and end the migration.</summary>
        public bool TakeBecameHost()
        {
            bool due = _becameHost;
            _becameHost = false;
            return due;
        }

        /// <summary>After <see cref="TakeBecameHost"/>: each host this member moved from, one per call, to leave as if its connection
        /// closed.</summary>
        public bool NextMovedFrom(out uint peer)
        {
            uint from = 0;
            if (!Next(MovedFrom, ref from, out peer))
                return false;
            ((Peer*)_peers.Ptr)[peer].Flags &= unchecked((byte)~MovedFrom);
            return true;
        }

        /// <summary>Each frame on a host-client successor: a member of the table it took over that has not reconnected within
        /// <see cref="MigrationReconnectSeconds"/>, one per call, to leave as if its connection closed; it left with the old host.</summary>
        public bool NextUnreturnedMember(NetickWorld world, NetickEntityId members, ref NetickConnections connections, double now, out uint peer)
        {
            peer = 0;
            if (_awaitedUntil <= 0 || now < _awaitedUntil)
                return false;
            uint from = 0;
            while (Next(Awaited, ref from, out peer))
            {
                ((Peer*)_peers.Ptr)[peer].Flags &= unchecked((byte)~Awaited);
                if (NetickMembers.Get(NetickMembers.Read(world, members), peer).IsPresent && connections.ConnectionFor(peer) == NetickWorld.InvalidConnection)
                    return true;
            }

            _awaitedUntil = 0;
            return false;
        }

        private void TakeSnapshot(NetickWorld world, ref NetickConnections connections, double now, int messageBytes)
        {
            _snapshotDue = now + MigrationSnapshotSeconds;
            if (!_writer.Capture(world))
                return;
            uint previous = _writer.PreviousId;
            int  cursor   = 0;
            while (connections.NextConnection(ref cursor, out _, out uint peer, out _))
            {
                Peer* p = PeerAt(peer);
                p->Delta = previous != 0 && p->Held == previous;
                int length = p->Delta ? _writer.Delta.Length : _writer.Full.Length;
                if (p->Delta)
                    MigrationSnapshotBytes = length;
                else
                    MigrationSnapshotFullBytes = length;
                (p->Next, p->Count) = (0, SnapshotParts(length, messageBytes));
                _snapshotBusy       |= p->Count > 0;
            }
        }

        private bool SendPart(NetickWorld world, long conn, uint peer, Peer* p, ReadOnlySpan<byte> data, int messageBytes)
        {
            int                start = p->Next * (messageBytes - SnapshotHeader);
            ReadOnlySpan<byte> slice = data.Slice(start, Math.Min(messageBytes - SnapshotHeader, data.Length - start));
            Span<byte>         part  = _part.Resize(SnapshotHeader + slice.Length);
            WriteSnapshotPart(part, _writer.Id, _writer.ImageLength, p->Next, p->Count, p->Delta ? _writer.PreviousId : 0, slice);
            return world.SendReliable(conn, peer, part) == NetickSendResult.Queued;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int SnapshotParts(int bytes, int messageBytes)
        {
            int room = messageBytes - SnapshotHeader;
            if (room <= 0 || bytes <= 0)
                return 0;
            long parts = ((long)bytes + room - 1) / room;
            return parts <= ushort.MaxValue ? (int)parts : 0;
        }

        internal static void WriteSnapshotPart(Span<byte> part, uint id, int imageLength, int index, int count, uint previous, ReadOnlySpan<byte> slice)
        {
            part[0] = part[1] = part[3] = 0;
            part[2] = SnapshotPartKind;
            BinaryPrimitives.WriteUInt32LittleEndian(part.Slice(4), id);
            BinaryPrimitives.WriteInt32LittleEndian(part.Slice(8), imageLength);
            BinaryPrimitives.WriteUInt16LittleEndian(part.Slice(12), (ushort)index);
            BinaryPrimitives.WriteUInt16LittleEndian(part.Slice(14), (ushort)count);
            BinaryPrimitives.WriteUInt32LittleEndian(part.Slice(16), previous);
            slice.CopyTo(part.Slice(SnapshotHeader));
        }

        private void AwaitMembers(NetickWorld world, NetickEntityId members, ref NetickConnections connections, uint self, double now)
        {
            Any(Awaited, clear: true);
            ReadOnlySpan<int> table = NetickMembers.Read(world, members);
            bool              any   = false;
            for (uint p = 0; p < (uint)NetickMembers.Rows(table); p++)
                if (p != self && !Has(p, MovedFrom) && NetickMembers.Get(table, p).IsPresent && connections.ConnectionFor(p) == NetickWorld.InvalidConnection)
                {
                    PeerAt(p)->Flags |= Awaited;
                    any              = true;
                }

            _awaitedUntil = !any ? 0 : MigrationReconnectSeconds > 0f ? now + MigrationReconnectSeconds : double.PositiveInfinity;
        }

        private void ClearMigration()
        {
            _writer.Free();
            _reader.Free();
            (_buildId, _buildPrevious, _buildHost, _buildLength, _buildCount, _buildNext) = (0, 0, 0, 0, 0, 0);
            (_snapshotDue, _hostWaitUntil, _awaitedUntil)                                 = (0, 0, 0);
            (_snapshotBusy, _migrating, _becameHost, _followingMoved, HostLostReason)     = (false, false, false, false, default);
            (MigrationSnapshotBytes, MigrationSnapshotFullBytes)                          = (0, 0);
        }

        private void FreeMigration()
        {
            _build.Free();
            _part.Free();
        }
    }
}
