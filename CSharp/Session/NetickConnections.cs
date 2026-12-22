using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>Why a connection to a peer closed.</summary>
    public enum NetickDisconnectReason : byte
    {
        Lost,     // it dropped, or the peer stopped without saying goodbye
        Left,     // the peer left the session
        Kicked    // the session host removed the peer, or this peer, or the connection broke the protocol
    }

    /// <summary>Why <see cref="NetickConnectionEventType.Close"/> asks for a connection to be closed.</summary>
    public enum NetickCloseReason : byte
    {
        Done,               // its part in the session is over
        Timeout,            // the handshake did not finish in time
        Undecided,          // the integration did not decide on its request in time
        IdentityMismatch,   // the identity in its hello is not the one its platform reports
        NoPeerId,           // it asked for a peer id and none is free
        NotAdmitted,        // the world could not take its peer id (Peer)
        BadPeerId,          // the session host gave a peer id this world cannot hold (Peer)
        CoreKick            // the core flagged it (KickReason)
    }

    public enum NetickConnectionEventType : byte
    {
        None,
        Request,          // a member asks to join (Identity, Flags, data: its connection data): Accept or Refuse it
        Refusing,         // this side turned a member away (FailedReason; Peer when its peer id was taken)
        Connected,        // admitted: Peer, Conn, Role, Flags, Identity
        Disconnected,     // gone from the session: Peer, Conn (still in the world until the next PollEvent), Reason, ApplyLeave
        SettingsArrived,  // a member with no world got its session's settings (Peer: the id it was given, else 0; data: the settings): begin the session, then SessionBegun or Reject
        PeerIdAssigned,   // the session host gave this member its peer id (Peer): remake the world with it, then PeerIdAdopted
        Rejected,         // a compatibility check failed, either side's (Result)
        Failed,           // this member's attempt to join failed (FailedReason; data: the refusal's bytes)
        Kicked,           // the session host removed this member (data: its bytes); every connection closes
        Close             // close the transport connection (CloseReason)
    }

    public struct NetickConnectionEvent
    {
        public NetickConnectionEventType Type;
        public int                       Connection;   // the transport's connection id
        public uint                      Peer;
        public uint                      Epoch;        // SettingsArrived / PeerIdAssigned: occupancy epoch for the peer slot
        public long                      Conn;         // the world's connection
        public ulong                     Identity;
        public NetickHelloRole           Role;
        public NetickHelloFlags          Flags;
        public bool                      ApplyLeave;   // Disconnected: the integration applies the peer's leave policies
        public NetickDisconnectReason    Reason;
        public ConnectionFailedReason    FailedReason;
        public NetickCompatibilityResult Result;
        public NetickCloseReason         CloseReason;
        public NetickKickReason          KickReason;
    }

    /// <summary>A session's transport connections, admitted through the handshake into the world's connections. It does
    /// no I/O: the integration reports what its transport did (a connection opened, a control datagram arrived, it
    /// closed, the time) and carries out what comes back: datagrams to send (<see cref="PopSend"/>) and events to decide
    /// or react to (<see cref="PollEvent"/>). Its control messages ride ordinary datagrams, sent again until
    /// acknowledged and delivered once in order, so a transport only has to move datagrams. It adds a peer's world
    /// connection as the peer is admitted and removes it once the integration has handled its departure.
    ///
    /// <para>A struct that owns memory: keep it in a field or component, never copy it, and call <see cref="Free"/>
    /// once.</para></summary>
    public unsafe struct NetickConnections
    {
        /// <summary>What this side's hello says it is.</summary>
        public NetickHelloRole Role;

        /// <summary>A server or host: it decides on each member, answers preflights with its settings, and only
        /// then greets back.</summary>
        public bool Approves;

        /// <summary>A server, host or relay hub: no remote's hello makes that remote its hub.</summary>
        public bool IsServer;

        /// <summary>The session's host: only it hands out peer ids.</summary>
        public bool IsSessionHost;

        /// <summary>A client: with no world yet it greets with a preflight for the session's settings.</summary>
        public bool Preflights;

        /// <summary>A mesh peer waiting for its room's settings: it holds the hellos it gets until it has a world.</summary>
        public bool HoldsGreetings;

        /// <summary>Started without a peer id: the session host gives it one.</summary>
        public bool AwaitingPeerId;

        /// <summary>A client that asks to watch rather than play.</summary>
        public bool Spectates;

        public uint  Self;
        public ulong Identity;
        public ulong ApplicationProtocol;

        /// <summary>Seconds a connection has to finish the handshake; 0 or less waits for ever.</summary>
        public float TimeoutSeconds;

        /// <summary>Peer ids the session holds; 0 for the core's default.</summary>
        public int MaxPeers;

        /// <summary>Maximum admitted connections at once; 0 for no cap beyond MaxPeers.</summary>
        public int MaxConnections;

        /// <summary>The world that holds the connections; default while there is none.</summary>
        public NetickWorld World;

        /// <summary>The member table (<see cref="NetickMembers"/>), which says which peer ids are taken.</summary>
        public NetickEntityId Members;

        private enum Stage : byte
        {
            Free,
            Pending,
            Asked,
            Admitted,
            Lingering
        }

        private enum Held : byte
        {
            None,
            ServerHello,
            Greeting,
            WaitsForId
        }

        private struct Entry
        {
            public int              Connection;
            public Stage            Stage;
            public Held             Held;
            public bool             Rejected, Greeted;
            public NetickHelloRole  Role;
            public NetickHelloFlags Flags;
            public uint             Peer;
            public ulong            Identity, Vouched;
            public long             Conn;
            public double           Deadline;
            public NativeBytes      Bytes;
        }

        // A transport connection's control messages, numbered in order. Each is sent again until acknowledged and
        // delivered once, in order. It lives while the connection is open, past its entry (a kick lingers).
        private struct Channel
        {
            public int         Connection;
            public bool        Open;
            public ushort      NextSend, Unacked, NextRecv;
            public double      ResendAt;
            public NativeBytes Pending;   // the unacknowledged datagrams, in order: [length, 4 bytes][datagram, padded to 4]
        }

        private NativeBytes _entries;    // Entry[_entryCount]
        private NativeBytes _channels;   // Channel[_channelCount]
        private int         _entryCount, _channelCount, _admitted;
        private int         _timedEntries, _unackedChannels;
        private IndexMap    _byConnection, _byConn, _byPeer, _channelOf;
        private NativeBytes _connectionData, _settings;
        private NativeBytes _sends, _events, _current;
        private int         _sendRead, _eventRead;
        private long        _release;   // the core connection of the last Disconnected polled, removed at the next poll
        private bool        _releasing;
        private double      _now;
        private bool        _leaving;

        private const double RejectSeconds = 1.0, LingerSeconds = 2.0, ResendSeconds = 0.25;

        /// <summary>Peers in the session.</summary>
        public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _admitted; }

        /// <summary><see cref="Leave"/> was called.</summary>
        public bool IsLeaving { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _leaving; }

        /// <summary>The bytes this side connects with, up to <see cref="NetickControl.MaxData"/>.</summary>
        public ReadOnlySpan<byte> ConnectionData { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _connectionData.Span; }

        public void SetConnectionData(ReadOnlySpan<byte> data)
        {
            if (data.Length > NetickControl.MaxData)
                throw new ArgumentException($"Connection data is at most {NetickControl.MaxData} bytes.", nameof(data));
            _connectionData.Set(data);
        }

        /// <summary>The session's settings (<see cref="NetickSessionSettings"/>) a server or host answers a preflight with.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetSessionSettings(ReadOnlySpan<byte> settings) => _settings.Set(settings);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool HasWorld() => !World.Id.IsNull && World.IsValid;

        /// <summary>A transport connection opened. <paramref name="vouchedIdentity"/> is the identity its platform
        /// reports for the remote, 0 when it cannot say.</summary>
        public void Opened(int connection, double now, ulong vouchedIdentity = 0)
        {
            _now = now;
            OpenChannel(connection);
            if (_byConnection.TryGet(connection, out _))
                return;
            int i = NewEntry(connection);
            SetStage(E(i), Stage.Pending);
            E(i)->Vouched  = vouchedIdentity;
            E(i)->Deadline = TimeoutSeconds > 0f ? now + TimeoutSeconds : double.PositiveInfinity;
            // A server or host answers once it has let the member in, and a peer waiting for its room's settings
            // once it has them.
            if (!Approves && (HasWorld() || Preflights))
                Greet(i);
        }

        /// <summary>A control datagram (<see cref="NetickControl.IsControlDatagram"/>) arrived on a transport connection.</summary>
        public void Received(int connection, ReadOnlySpan<byte> datagram, double now)
        {
            _now = now;
            if (datagram.Length < NetickControl.FrameBytes || !_channelOf.TryGet(connection, out int c))
                return;
            Channel* ch       = C(c);
            ushort   sequence = (ushort)(datagram[1] | datagram[2] << 8);
            if (datagram[0] == NetickControl.FrameAck)
                Acknowledge(ch, sequence);
            if (datagram[0] != NetickControl.FrameMessage)
                return;
            bool next = sequence == ch->NextRecv;
            if (next)
                ch->NextRecv++;
            SendAck(connection, ch->NextRecv);   // a repeat, or one past a lost message, says what is still wanted
            if (next)
                Deliver(connection, datagram.Slice(NetickControl.FrameBytes));
        }

        /// <summary>A transport connection closed.</summary>
        public void Closed(int connection, double now)
        {
            _now = now;
            CloseChannel(connection);
            if (!_byConnection.TryGet(connection, out int i))
                return;
            if (!Approves && !_leaving && Waiting(i) && !E(i)->Rejected)
                Event(NetickConnectionEventType.Failed, connection).FailedReason = ConnectionFailedReason.Timeout;
            Remove(i, applyLeave: true, _leaving ? NetickDisconnectReason.Left : NetickDisconnectReason.Lost);
        }

        private void Deliver(int connection, ReadOnlySpan<byte> data)
        {
            if (!_byConnection.TryGet(connection, out int i))
                return;
            switch (NetickControl.Kind(data))
            {
                case NetickControlKind.Reject:
                    {
                        bool pending  = Waiting(i);
                        bool rejected = E(i)->Rejected;
                        if (!pending && E(i)->Stage != Stage.Admitted)
                            return;
                        NetickControl.TryReadReject(data, out NetickCompatibilityResult result);
                        if (!pending || !rejected)
                        {
                            Event(NetickConnectionEventType.Rejected, connection).Result = result;
                            if (pending && !Approves)
                                Event(NetickConnectionEventType.Failed, connection).FailedReason = ConnectionFailedReason.Incompatible;
                        }

                        if (pending)
                            FreeEntry(i);
                        Close(connection, NetickCloseReason.Done);
                        return;
                    }
                case NetickControlKind.Refuse:
                    {
                        if (!Waiting(i))
                            return;
                        NetickControl.TryReadRefuse(data, out ConnectionFailedReason reason, out ReadOnlySpan<byte> why);
                        FreeEntry(i);
                        Event(NetickConnectionEventType.Failed, connection, why).FailedReason = reason;
                        Close(connection, NetickCloseReason.Done);
                        return;
                    }
                case NetickControlKind.AssignPeerId:
                    NetickControl.TryReadAssignPeerId(data, out uint assigned, out uint assignedEpoch);
                    PeerIdArrived(i, assigned, assignedEpoch);
                    return;
                case NetickControlKind.Bye:
                    if (E(i)->Stage == Stage.Admitted)
                    {
                        Remove(i, applyLeave: true, NetickDisconnectReason.Left);
                        Close(connection, NetickCloseReason.Done);
                    }
                    else if (Waiting(i))
                    {
                        FreeEntry(i);
                        Close(connection, NetickCloseReason.Done);
                    }

                    return;
                case NetickControlKind.Kick:
                    if (E(i)->Stage == Stage.Admitted && FromSessionHost(i) && NetickControl.TryReadKick(data, out ReadOnlySpan<byte> kick))
                        KickedOut(kick);
                    return;
                case NetickControlKind.Session:
                    NetickControl.TryReadSession(data, out uint peer, out ReadOnlySpan<byte> settings, out uint sessionEpoch);
                    SettingsArrived(i, peer, sessionEpoch, settings);
                    return;
            }

            ReadHello(i, data);
        }

        /// <summary>The time passed: control messages still unacknowledged go again, and handshakes that ran out,
        /// connections done lingering, and those the core flagged close.</summary>
        public void Update(double now)
        {
            _now = now;
            if (_unackedChannels > 0)
                for (int c = 0; c < _channelCount; c++)
                {
                    Channel* ch = C(c);
                    if (!ch->Open || ch->NextSend == ch->Unacked || ch->ResendAt > now)
                        continue;
                    ch->ResendAt = now + ResendSeconds;
                    for (int at = 0; at < ch->Pending.Length;)
                    {
                        int length = *(int*)(ch->Pending.Ptr + at);
                        Out(ch->Connection, new ReadOnlySpan<byte>(ch->Pending.Ptr + at + 4, length));
                        at += 4 + ((length + 3) & ~3);
                    }
                }

            if (_timedEntries > 0)
                for (int i = 0; i < _entryCount; i++)
                {
                    Entry* e = E(i);
                    if (e->Stage == Stage.Lingering && e->Deadline <= now)
                    {
                        int connection = e->Connection;
                        FreeEntry(i);
                        Close(connection, NetickCloseReason.Done);
                    }
                    else if (Waiting(i) && e->Deadline <= now)
                    {
                        int               connection = e->Connection;
                        NetickCloseReason why        = e->Stage == Stage.Asked ? NetickCloseReason.Undecided : e->Rejected ? NetickCloseReason.Done : NetickCloseReason.Timeout;
                        if (!e->Rejected && !Approves && !_leaving && e->Stage != Stage.Asked)
                            Event(NetickConnectionEventType.Failed, connection).FailedReason = ConnectionFailedReason.Timeout;
                        FreeEntry(i);
                        Close(connection, why);
                    }
                }

            if (!HasWorld())
                return;
            int cursor = 0;
            while (World.NextKick(ref cursor, out long conn, out NetickKickReason reason))
                if (_byConn.TryGet(conn, out int i))
                {
                    int  connection = E(i)->Connection;
                    uint peer       = E(i)->Peer;
                    Remove(i, applyLeave: true, NetickDisconnectReason.Kicked);
                    ref NetickConnectionEvent close = ref Close(connection, NetickCloseReason.CoreKick);
                    close.KickReason = reason;
                    close.Peer       = peer;
                }
        }

        /// <summary>Let in the member a <see cref="NetickConnectionEventType.Request"/> asked about, unless the
        /// session filled up meanwhile; it is refused as ServerFull then.</summary>
        public void Accept(int connection)
        {
            if (!_byConnection.TryGet(connection, out int i) || E(i)->Stage != Stage.Asked)
                return;
            SetStage(E(i), Stage.Pending);
            if (Fits(i))
                AdmitAsked(i);
        }

        /// <summary>Turn away the member a <see cref="NetickConnectionEventType.Request"/> asked about, with bytes it
        /// can read.</summary>
        public void Refuse(int connection, ReadOnlySpan<byte> data)
        {
            if (data.Length > NetickControl.MaxData)
                throw new ArgumentException($"Refusal data is at most {NetickControl.MaxData} bytes.", nameof(data));
            if (!_byConnection.TryGet(connection, out int i) || E(i)->Stage != Stage.Asked)
                return;
            SetStage(E(i), Stage.Pending);
            Refuse(i, ConnectionFailedReason.Refused, data);
        }

        /// <summary>Turn away a connection still in its handshake as incompatible.</summary>
        public void Reject(int connection, NetickCompatibilityResult result)
        {
            if (_byConnection.TryGet(connection, out int i))
                RejectPending(i, result);
        }

        /// <summary>The session began with <paramref name="world"/>: the server whose settings it took is admitted, unless its
        /// descriptor does not match the world (false then: the session should end), and a peer greets the members it held.</summary>
        public bool SessionBegun(NetickWorld world)
        {
            World = world;
            bool ok = true;
            for (int i = 0; i < _entryCount; i++)
                if (Waiting(i) && !E(i)->Rejected && E(i)->Held == Held.ServerHello)
                {
                    NetickCompatibilityResult result = World.ValidateCompatibility(E(i)->Bytes.Span);
                    if (result != NetickCompatibilityResult.Compatible)
                    {
                        RejectPending(i, result);
                        ok = false;
                        continue;
                    }

                    E(i)->Held = Held.None;
                    E(i)->Bytes.Clear();
                    Admit(i);
                }

            if (Approves)
                return ok;
            for (int i = 0; i < _entryCount; i++)
                if (Waiting(i) && !E(i)->Rejected && !E(i)->Greeted)
                    Greet(i);
            for (int i = 0; i < _entryCount; i++)
                if (Waiting(i) && !E(i)->Rejected && E(i)->Held == Held.Greeting)
                {
                    var greeting = new NativeBytes();
                    greeting.Set(E(i)->Bytes.Span);
                    E(i)->Held = Held.None;
                    E(i)->Bytes.Clear();
                    ReadHello(i, greeting.Span);
                    greeting.Free();
                }

            return ok;
        }

        /// <summary>This member took the peer id its session host gave it, with a world made again for it: every other
        /// connection is greeted again, and the hellos that waited are admitted, the session host's first.</summary>
        public void PeerIdAdopted(NetickWorld world, uint self, int hostConnection)
        {
            World          = world;
            Self           = self;
            AwaitingPeerId = false;
            for (int i = 0; i < _entryCount; i++)
                if (Waiting(i) && !E(i)->Rejected && E(i)->Connection != hostConnection)
                    Greet(i);
            if (_byConnection.TryGet(hostConnection, out int host) && !E(host)->Rejected && E(host)->Held == Held.WaitsForId)
                AdmitHeld(host);
            for (int i = 0; i < _entryCount; i++)
                if (Waiting(i) && !E(i)->Rejected && E(i)->Held == Held.WaitsForId)
                    AdmitHeld(i);
        }

        /// <summary>Kick <paramref name="peer"/> on the session host: each of its connections is told, leaves the
        /// session, and stays open a moment so the member reads why. False when none led to it.</summary>
        public bool Kick(uint peer, ReadOnlySpan<byte> data)
        {
            if (data.Length > NetickControl.MaxData)
                throw new ArgumentException($"Kick data is at most {NetickControl.MaxData} bytes.", nameof(data));
            bool had = false;
            while (TryGetMember(peer, out int i))
            {
                had = true;
                int        connection = E(i)->Connection;
                Span<byte> kick       = stackalloc byte[NetickControl.KickBytes(data.Length)];
                NetickControl.WriteKick(kick, data);
                Send(connection, kick);
                Remove(i, applyLeave: true, NetickDisconnectReason.Kicked);
                Linger(connection);
            }

            return had;
        }

        /// <summary>Close every connection to <paramref name="peer"/> without a word: it leaves the session for
        /// <paramref name="reason"/>. <paramref name="applyLeave"/> is carried on its Disconnected event.</summary>
        public void Drop(uint peer, NetickDisconnectReason reason, bool applyLeave)
        {
            while (_byPeer.TryGet(peer, out int i))
            {
                int connection = E(i)->Connection;
                Remove(i, applyLeave, reason);
                Close(connection, NetickCloseReason.Done);
            }
        }

        /// <summary>Leave the session: every connected member is told, and its connections closing from now on report
        /// <see cref="NetickDisconnectReason.Left"/>.</summary>
        public void Leave()
        {
            _leaving = true;
            Span<byte> bye = stackalloc byte[1];
            NetickControl.WriteBye(bye);
            for (int i = 0; i < _entryCount; i++)
                if (E(i)->Stage == Stage.Admitted)
                    Send(E(i)->Connection, bye);
        }

        /// <summary>Forget everything of the session, for the next one: no event or send is reported for it.</summary>
        public void Clear()
        {
            for (int i = 0; i < _entryCount; i++)
                E(i)->Bytes.Free();
            for (int c = 0; c < _channelCount; c++)
                C(c)->Pending.Free();
            _entryCount = _channelCount = _admitted = _timedEntries = _unackedChannels = 0;
            _channelOf.Clear();
            _byConnection.Clear();
            _byConn.Clear();
            _byPeer.Clear();
            _sends.Clear();
            _events.Clear();
            _sendRead  = _eventRead = 0;
            _releasing = _leaving = false;
            World      = default;
            Members    = default;
        }

        public void Free()
        {
            for (int i = 0; i < _entryCount; i++)
                E(i)->Bytes.Free();
            for (int c = 0; c < _channelCount; c++)
                C(c)->Pending.Free();
            _entries.Free();
            _channels.Free();
            _channelOf.Free();
            _byConnection.Free();
            _byConn.Free();
            _byPeer.Free();
            _connectionData.Free();
            _settings.Free();
            _sends.Free();
            _events.Free();
            _current.Free();
            this = default;
        }

        /// <summary>The next datagram to send with the transport's Send: its transport connection and bytes, valid until
        /// the next call.</summary>
        public bool PopSend(out int connection, out ReadOnlySpan<byte> bytes)
        {
            if (_sendRead >= _sends.Length)
            {
                _sends.Clear();
                _sendRead  = 0;
                connection = 0;
                bytes      = default;
                return false;
            }

            byte* p      = _sends.Ptr + _sendRead;
            int   length = *(int*)(p + 4);
            connection = *(int*)p;
            _current.Set(new ReadOnlySpan<byte>(p + 8, length));
            bytes     = _current.Span;
            _sendRead += 8 + ((length + 7) & ~7);
            return true;
        }

        /// <summary>The next event, and its bytes, valid until the next call. A Disconnected event's connection stays in
        /// the world until this is called again, so the integration can apply the peer's leave first.</summary>
        public bool PollEvent(out NetickConnectionEvent e, out ReadOnlySpan<byte> data)
        {
            if (_releasing)
            {
                _releasing = false;
                if (HasWorld())
                    World.RemoveConnection(_release);
            }

            if (_eventRead >= _events.Length)
            {
                _events.Clear();
                _eventRead = 0;
                e          = default;
                data       = default;
                return false;
            }

            byte* p      = _events.Ptr + _eventRead;
            int   length = *(int*)p;
            e = *(NetickConnectionEvent*)(p + 8);
            _current.Set(new ReadOnlySpan<byte>(p + 8 + sizeof(NetickConnectionEvent), length));
            data       = _current.Span;
            _eventRead += 8 + sizeof(NetickConnectionEvent) + ((length + 7) & ~7);
            if (e.Type == NetickConnectionEventType.Disconnected)
            {
                _release   = e.Conn;
                _releasing = true;
            }

            return true;
        }

        /// <summary>The world's connection to <paramref name="peer"/>; invalid without one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long ConnectionFor(uint peer) => _byPeer.TryGet(peer, out int i) ? E(i)->Conn : NetickWorld.InvalidConnection;

        /// <summary>The transport connection to <paramref name="peer"/>; false without one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetTransportFor(uint peer, out int connection)
        {
            bool found = _byPeer.TryGet(peer, out int i);
            connection = found ? E(i)->Connection : 0;
            return found;
        }

        /// <summary>The peer and world connection of an admitted transport connection.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetPeer(int connection, out uint peer, out long conn)
        {
            if (_byConnection.TryGet(connection, out int i) && E(i)->Stage == Stage.Admitted)
            {
                peer = E(i)->Peer;
                conn = E(i)->Conn;
                return true;
            }

            peer = 0;
            conn = NetickWorld.InvalidConnection;
            return false;
        }

        /// <summary>The transport connection behind a world connection.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetTransport(long conn, out int connection)
        {
            bool found = _byConn.TryGet(conn, out int i);
            connection = found ? E(i)->Connection : 0;
            return found;
        }

        /// <summary>A transport connection still in its handshake (not turned away).</summary>
        public bool IsPending(int connection) => _byConnection.TryGet(connection, out int i) && Waiting(i) && !E(i)->Rejected;

        /// <summary>Walk the admitted connections: start the cursor at zero and call until false.</summary>
        public bool NextConnection(ref int cursor, out int connection, out uint peer, out long conn)
        {
            for (; cursor < _entryCount; cursor++)
            {
                Entry* e = E(cursor);
                if (e->Stage != Stage.Admitted)
                    continue;
                connection = e->Connection;
                peer       = e->Peer;
                conn       = e->Conn;
                cursor++;
                return true;
            }

            connection = 0;
            peer       = 0;
            conn       = NetickWorld.InvalidConnection;
            return false;
        }

        /// <summary>The identity the member on <paramref name="connection"/> joined with; 0 when unknown.</summary>
        public ulong IdentityOf(int connection) => _byConnection.TryGet(connection, out int i) ? E(i)->Identity : 0;

        /// <summary>A peer id for a member asking for one, from the member table and the connections (<see cref="NetickMembers.FreePeerId"/>).</summary>
        public uint FreePeerId(ulong identity)
        {
            ReadOnlySpan<int> table = HasWorld() ? NetickMembers.Read(World, Members) : default;
            int               peers = MaxPeers > 0 ? MaxPeers : NetickMembers.Rows(table);
            if (peers <= 1)
                return 0;
            Span<byte> connected = peers <= 4096 ? stackalloc byte[peers] : new byte[peers];
            connected.Clear();
            for (int i = 0; i < _entryCount; i++)
                if (E(i)->Stage == Stage.Admitted && E(i)->Peer < (uint)peers)
                    connected[(int)E(i)->Peer] = 1;
            return NetickMembers.FreePeerId(table, identity, Self, connected);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetStage(Entry* e, Stage next)
        {
            bool wasTimed = e->Stage is Stage.Pending or Stage.Asked or Stage.Lingering;
            bool isTimed  = next is Stage.Pending or Stage.Asked or Stage.Lingering;
            if (wasTimed != isTimed)
                _timedEntries += isTimed ? 1 : -1;
            e->Stage = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Entry* E(int i) => (Entry*)_entries.Ptr + i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Waiting(int i) => E(i)->Stage is Stage.Pending or Stage.Asked;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Channel* C(int c) => (Channel*)_channels.Ptr + c;

        private static void Grow(ref NativeBytes table, int count, int size)
        {
            if ((count + 1) * size <= table.Length)
                return;
            var was = table;
            table = default;
            table.Resize(Math.Max(16, count * 2) * size).Clear();
            new ReadOnlySpan<byte>(was.Ptr, count * size).CopyTo(table.Span);
            was.Free();
        }

        private int NewEntry(int connection)
        {
            int i = 0;
            while (i < _entryCount && E(i)->Stage != Stage.Free)
                i++;
            if (i == _entryCount)
                Grow(ref _entries, _entryCount++, sizeof(Entry));

            NativeBytes bytes = E(i)->Bytes;   // a freed entry keeps its buffer
            *E(i)            = default;
            E(i)->Bytes      = bytes;
            E(i)->Connection = connection;
            E(i)->Conn       = NetickWorld.InvalidConnection;
            _byConnection.Set(connection, i);
            return i;
        }

        private void FreeEntry(int i)
        {
            Entry* e = E(i);
            _byConnection.Remove(e->Connection);
            e->Bytes.Clear();
            SetStage(e, Stage.Free);
            e->Held = Held.None;
        }

        private ref NetickConnectionEvent Event(NetickConnectionEventType type, int connection, ReadOnlySpan<byte> data = default)
        {
            int   at     = _events.Length;
            int   record = 8 + sizeof(NetickConnectionEvent) + ((data.Length + 7) & ~7);
            byte* p      = _events.Ptr;
            _events.Resize(at + record);
            p = _events.Ptr + at;
            new Span<byte>(p, record).Clear();
            *(int*)p = data.Length;
            data.CopyTo(new Span<byte>(p + 8 + sizeof(NetickConnectionEvent), data.Length));
            var e = (NetickConnectionEvent*)(p + 8);
            e->Type       = type;
            e->Connection = connection;
            return ref *e;
        }

        private void OpenChannel(int connection)
        {
            if (_channelOf.TryGet(connection, out _))
                return;
            int c = 0;
            while (c < _channelCount && C(c)->Open)
                c++;
            if (c == _channelCount)
                Grow(ref _channels, _channelCount++, sizeof(Channel));
            NativeBytes pending = C(c)->Pending;   // a closed channel keeps its buffer
            *C(c)            = default;
            C(c)->Pending    = pending;
            C(c)->Connection = connection;
            C(c)->Open       = true;
            _channelOf.Set(connection, c);
        }

        private void CloseChannel(int connection)
        {
            if (!_channelOf.TryGet(connection, out int c))
                return;
            _channelOf.Remove(connection);
            Channel* ch = C(c);
            if (ch->Open && ch->NextSend != ch->Unacked)
                _unackedChannels--;
            ch->Open = false;
            ch->Pending.Clear();
        }

        private void Send(int connection, ReadOnlySpan<byte> message)
        {
            if (!_channelOf.TryGet(connection, out int c))
                return;
            Channel* ch = C(c);
            if (ch->NextSend == ch->Unacked)
            {
                ch->ResendAt = _now + ResendSeconds;
                _unackedChannels++;
            }

            int length = NetickControl.FrameBytes + message.Length;
            int at     = ch->Pending.Length;
            ch->Pending.Resize(at + 4 + ((length + 3) & ~3));
            byte* p = ch->Pending.Ptr + at;
            *(int*)p = length;
            p[4]     = NetickControl.FrameMessage;
            p[5]     = (byte)ch->NextSend;
            p[6]     = (byte)(ch->NextSend >> 8);
            message.CopyTo(new Span<byte>(p + 4 + NetickControl.FrameBytes, message.Length));
            ch->NextSend++;
            Out(connection, new ReadOnlySpan<byte>(p + 4, length));
        }

        private void SendAck(int connection, ushort next)
        {
            Span<byte> frame = stackalloc byte[NetickControl.FrameBytes];
            frame[0] = NetickControl.FrameAck;
            frame[1] = (byte)next;
            frame[2] = (byte)(next >> 8);
            Out(connection, frame);
        }

        private void Acknowledge(Channel* ch, ushort next)
        {
            int arrived = (ushort)(next - ch->Unacked);
            if (arrived == 0 || arrived > (ushort)(ch->NextSend - ch->Unacked))
                return;
            byte* p    = ch->Pending.Ptr;
            int   skip = 0;
            for (int k = 0; k < arrived; k++)
                skip += 4 + ((*(int*)(p + skip) + 3) & ~3);
            int rest = ch->Pending.Length - skip;
            new ReadOnlySpan<byte>(p + skip, rest).CopyTo(new Span<byte>(p, rest));
            ch->Pending.Resize(rest);
            ch->Unacked  = next;
            ch->ResendAt = _now + ResendSeconds;
            if (ch->NextSend == ch->Unacked)
                _unackedChannels--;
        }

        private void Out(int connection, ReadOnlySpan<byte> datagram)
        {
            int at     = _sends.Length;
            int record = 8 + ((datagram.Length + 7) & ~7);
            _sends.Resize(at + record);
            byte* p = _sends.Ptr + at;
            *(int*)p       = connection;
            *(int*)(p + 4) = datagram.Length;
            datagram.CopyTo(new Span<byte>(p + 8, datagram.Length));
        }

        private ref NetickConnectionEvent Close(int connection, NetickCloseReason reason)
        {
            CloseChannel(connection);
            ref NetickConnectionEvent close = ref Event(NetickConnectionEventType.Close, connection);
            close.CloseReason = reason;
            return ref close;
        }

        private void Linger(int connection)
        {
            int i = NewEntry(connection);
            SetStage(E(i), Stage.Lingering);
            E(i)->Deadline = _now + LingerSeconds;
        }

        // A member waiting for its peer id says so, and the session host says it is one: only it hands out ids. One
        // with no world yet greets with a preflight and asks for the session's settings.
        private void Greet(int i)
        {
            var        hello   = new NetickHello
            {
                Role     = Role,
                Flags    = (AwaitingPeerId ? NetickHelloFlags.WantsPeerId : 0) | (IsSessionHost ? NetickHelloFlags.SessionHost : 0) | (Spectates ? NetickHelloFlags.Spectates : 0),
                Peer     = Self,
                Identity = Identity
            };
            Span<byte> bytes   = stackalloc byte[NetickControl.HelloBytes(_connectionData.Length)];
            bool       written = HasWorld() ? NetickControl.WriteHello(bytes, hello, World, _connectionData.Span)
                                      : NetickControl.WritePreflightHello(bytes, hello, ApplicationProtocol, _connectionData.Span);
            if (!written)
            {
                RejectPending(i, NetickCompatibilityResult.InvalidDescriptor);
                return;
            }

            Send(E(i)->Connection, bytes);
            E(i)->Greeted = true;
        }

        private void ReadHello(int i, ReadOnlySpan<byte> data)
        {
            if (E(i)->Stage != Stage.Pending || E(i)->Rejected)
                return;
            if (!NetickControl.TryReadHello(data, out NetickHello remote, out ReadOnlySpan<byte> descriptor, out ReadOnlySpan<byte> connectionData))
            {
                RejectPending(i, NetickCompatibilityResult.InvalidDescriptor);
                return;
            }

            int connection = E(i)->Connection;
            if (E(i)->Vouched != 0 && E(i)->Vouched != remote.Identity)
            {
                FreeEntry(i);
                Close(connection, NetickCloseReason.IdentityMismatch);
                return;
            }

            E(i)->Role     = remote.Role;
            E(i)->Flags    = remote.Flags;
            E(i)->Peer     = remote.Peer;
            E(i)->Identity = remote.Identity;
            bool preflight = (remote.Flags & NetickHelloFlags.TakesSession) != 0;
            if (!HasWorld())
            {
                // Nothing to judge a hello by yet. A server's waits for the session's settings, which follow it; a
                // peer's, for the room's, and is read again once they are here.
                if (HoldsGreetings && !preflight)
                {
                    E(i)->Held = Held.Greeting;
                    E(i)->Bytes.Set(data);
                }
                else if (preflight || remote.Role != NetickHelloRole.Server)
                    RejectPending(i, NetickCompatibilityResult.InvalidDescriptor);
                else
                {
                    E(i)->Held = Held.ServerHello;
                    E(i)->Bytes.Set(descriptor);
                }

                return;
            }

            // A host-client client only connects to a server: close early dials from another client
            // during host migration so the caller retries once this member becomes the new host.
            if (Preflights && !IsServer && remote.Role != NetickHelloRole.Server)
            {
                FreeEntry(i);
                Close(connection, NetickCloseReason.Done);
                return;
            }

            // Only a server or host hands out its session's settings, so only it takes a preflight.
            NetickCompatibilityResult result = !preflight ? World.ValidateCompatibility(descriptor)
                                              : Approves ? World.ValidatePreflight(descriptor)
                                              : NetickCompatibilityResult.InvalidDescriptor;
            if (result != NetickCompatibilityResult.Compatible)
            {
                RejectPending(i, result);
                return;
            }

            if (Approves)
            {
                if (!Fits(i))
                    return;
                SetStage(E(i), Stage.Asked);
                ref NetickConnectionEvent request = ref Event(NetickConnectionEventType.Request, connection, connectionData);
                request.Identity = remote.Identity;
                request.Flags    = remote.Flags;
                request.Peer     = remote.Peer;
                return;
            }

            bool wantsId = (remote.Flags & NetickHelloFlags.WantsPeerId) != 0;
            if (wantsId && !IsSessionHost)
                return;
            if (AwaitingPeerId)
            {
                E(i)->Held = Held.WaitsForId;
                return;
            }

            if (wantsId)
            {
                E(i)->Peer = FreePeerId(remote.Identity);
                if (E(i)->Peer == 0)
                {
                    FreeEntry(i);
                    Close(connection, NetickCloseReason.NoPeerId);
                    return;
                }
            }

            if (Admit(i) && wantsId)
                SendPeerId(connection, E(i)->Peer, PeerEpoch(E(i)->Peer));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint PeerEpoch(uint peer) => HasWorld() ? NetickMembers.EpochOf(NetickMembers.Read(World, Members), peer) : 0u;

        private int AdmittedCount()
        {
            int count = 0;
            for (int k = 0; k < _entryCount; k++)
                if (E(k)->Stage == Stage.Admitted)
                    count++;
            return count;
        }

        private bool Fits(int i)
        {
            if (MaxConnections > 0 && AdmittedCount() >= MaxConnections)
            {
                Refuse(i, ConnectionFailedReason.ServerFull, default);
                return false;
            }

            if ((E(i)->Flags & NetickHelloFlags.WantsPeerId) != 0)
            {
                if (FreePeerId(E(i)->Identity) != 0)
                    return true;
                Refuse(i, ConnectionFailedReason.ServerFull, default);
                return false;
            }

            uint peer = E(i)->Peer;
            if (peer != Self && (MaxPeers <= 0 || peer < (uint)MaxPeers) && ConnectionFor(peer) == NetickWorld.InvalidConnection)
                return true;
            Refuse(i, ConnectionFailedReason.Refused, default, takenPeer: peer);
            return false;
        }

        // The hello, then the session's settings to a member that asked for them, or its peer id if it asked for one,
        // then the admission: a member knows this side before anything from it reaches it.
        private void AdmitAsked(int i)
        {
            int connection = E(i)->Connection;
            Greet(i);
            bool takesSession = (E(i)->Flags & NetickHelloFlags.TakesSession) != 0;
            bool wantsId      = (E(i)->Flags & NetickHelloFlags.WantsPeerId) != 0;
            if (wantsId)
                E(i)->Peer = FreePeerId(E(i)->Identity);
            uint epoch = PeerEpoch(E(i)->Peer);
            if (takesSession)
                SendSession(connection, wantsId ? E(i)->Peer : 0, epoch);
            else if (wantsId)
                SendPeerId(connection, E(i)->Peer, epoch);
            Admit(i);
        }

        private void AdmitHeld(int i)
        {
            E(i)->Held = Held.None;
            Admit(i);
        }

        private bool Admit(int i)
        {
            Entry* e          = E(i);
            uint   peer       = e->Peer;
            bool   usable     = peer != Self && (MaxPeers <= 0 || peer < (uint)MaxPeers);
            long   conn       = usable && HasWorld() ? World.AddConnection(NetworkPlayerId.FromNative(peer)) : NetickWorld.InvalidConnection;
            int    connection = e->Connection;
            if (conn == NetickWorld.InvalidConnection)
            {
                FreeEntry(i);
                Close(connection, NetickCloseReason.NotAdmitted).Peer = peer;
                return false;
            }

            e = E(i);
            if (e->Role == NetickHelloRole.Relay && !IsServer)
                World.SetRelay(conn, true);   // the core lets only this connection speak for other peers
            Bind(i, conn);
            ref NetickConnectionEvent ev = ref Event(NetickConnectionEventType.Connected, connection);
            ev.Peer     = peer;
            ev.Conn     = conn;
            ev.Role     = e->Role;
            ev.Flags    = e->Flags;
            ev.Identity = e->Identity;
            return true;
        }

        private void Bind(int i, long conn)
        {
            Entry* e = E(i);
            SetStage(e, Stage.Admitted);
            e->Conn = conn;
            e->Held = Held.None;
            e->Bytes.Clear();
            _byConn.Set(conn, i);
            _byPeer.Set(e->Peer, i);
            _admitted++;
        }

        private void Remove(int i, bool applyLeave, NetickDisconnectReason reason)
        {
            Entry* e = E(i);
            if (e->Stage != Stage.Admitted)
            {
                FreeEntry(i);
                return;
            }

            ref NetickConnectionEvent ev = ref Event(NetickConnectionEventType.Disconnected, e->Connection);
            e             = E(i);
            ev.Peer       = e->Peer;
            ev.Conn       = e->Conn;
            ev.Identity   = e->Identity;
            ev.Role       = e->Role;
            ev.ApplyLeave = applyLeave;
            ev.Reason     = reason;
            _byConn.Remove(e->Conn);
            if (_byPeer.TryGet(e->Peer, out int at) && at == i)
                _byPeer.Remove(e->Peer);
            _admitted--;
            FreeEntry(i);
        }

        private void Refuse(int i, ConnectionFailedReason reason, ReadOnlySpan<byte> data, uint takenPeer = 0)
        {
            if (!Waiting(i) || E(i)->Rejected)
                return;
            E(i)->Rejected = true;
            E(i)->Deadline = _now + RejectSeconds;
            int                       connection = E(i)->Connection;
            ref NetickConnectionEvent ev         = ref Event(NetickConnectionEventType.Refusing, connection);
            ev.FailedReason = reason;
            ev.Peer         = takenPeer;
            Span<byte> refusal = stackalloc byte[NetickControl.RefuseBytes(data.Length)];
            NetickControl.WriteRefuse(refusal, reason, data);
            Send(connection, refusal);
        }

        private void RejectPending(int i, NetickCompatibilityResult result)
        {
            if (!Waiting(i) || E(i)->Rejected)
                return;
            E(i)->Rejected = true;
            E(i)->Deadline = _now + RejectSeconds;
            int connection = E(i)->Connection;
            Event(NetickConnectionEventType.Rejected, connection).Result = result;
            if (!Approves)
                Event(NetickConnectionEventType.Failed, connection).FailedReason = ConnectionFailedReason.Incompatible;
            Span<byte> rejection = stackalloc byte[NetickControl.RejectBytes];
            NetickControl.WriteReject(rejection, result);
            Send(connection, rejection);
        }

        private void SendPeerId(int connection, uint peer, uint epoch)
        {
            Span<byte> m = stackalloc byte[NetickControl.AssignBytes];
            NetickControl.WriteAssignPeerId(m, peer, epoch);
            Send(connection, m);
        }

        private void SendSession(int connection, uint peer, uint epoch)
        {
            int        bytes   = NetickControl.SessionBytes(_settings.Length);
            var        scratch = new NativeBytes();
            Span<byte> message = scratch.Resize(bytes);
            NetickControl.WriteSession(message, peer, _settings.Span, epoch);
            Send(connection, message);
            scratch.Free();
        }

        private void SettingsArrived(int i, uint peer, uint epoch, ReadOnlySpan<byte> settings)
        {
            if (HasWorld() || !Waiting(i) || E(i)->Held != Held.ServerHello)
                return;   // only a member waiting for its session, from the server it greeted
            if (peer >= NetickWorld.PeerReplay)
            {
                RejectPending(i, NetickCompatibilityResult.InvalidDescriptor);
                return;
            }

            ref NetickConnectionEvent ev = ref Event(NetickConnectionEventType.SettingsArrived, E(i)->Connection, settings);
            ev.Peer  = peer;
            ev.Epoch = epoch;
        }

        private void PeerIdArrived(int i, uint peer, uint epoch)
        {
            if (!AwaitingPeerId || E(i)->Held != Held.WaitsForId || (E(i)->Flags & NetickHelloFlags.SessionHost) == 0)
                return;   // only the session host hands out ids
            int connection = E(i)->Connection;
            if (peer == 0 || (MaxPeers > 0 && peer >= (uint)MaxPeers))
            {
                FreeEntry(i);
                Close(connection, NetickCloseReason.BadPeerId).Peer = peer;
                return;
            }

            ref NetickConnectionEvent ev = ref Event(NetickConnectionEventType.PeerIdAssigned, connection);
            ev.Peer  = peer;
            ev.Epoch = epoch;
        }

        private bool FromSessionHost(int i)
        {
            if (HasWorld() && World.IsValidEntity(Members))
                return World.StateOwner(Members).Native == E(i)->Peer;
            return (E(i)->Flags & NetickHelloFlags.SessionHost) != 0;
        }

        private void KickedOut(ReadOnlySpan<byte> data)
        {
            Event(NetickConnectionEventType.Kicked, 0, data);
            for (int i = 0; i < _entryCount; i++)
                if (E(i)->Stage == Stage.Admitted)
                {
                    int connection = E(i)->Connection;
                    Remove(i, applyLeave: true, NetickDisconnectReason.Kicked);
                    Close(connection, NetickCloseReason.Done);
                }
        }

        private bool TryGetMember(uint peer, out int i) => _byPeer.TryGet(peer, out i);
    }
}
