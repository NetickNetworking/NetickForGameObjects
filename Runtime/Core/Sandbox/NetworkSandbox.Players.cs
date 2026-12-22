using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    /// <summary>Traffic and RTT on the connection to one peer.</summary>
    public struct NetworkPeerStats
    {
        public float RttMs, JitterMs;
        public float InKBps, OutKBps;
        /// <summary>0 to 1: the share of the peer's packets lost on their way here, and of this peer's on their way there.</summary>
        public float InPacketLoss, OutPacketLoss;
        /// <summary>The peer's reported <see cref="NetworkMonitor.TickTime"/> in seconds; at FixedDeltaTime or more it cannot keep up.</summary>
        public float TickTime;
    }

    /// <summary>A read-only view of a sandbox's players (<see cref="NetworkSandbox.Players"/>). A foreach over it makes no garbage.</summary>
    public readonly struct NetworkPlayerList : IReadOnlyList<NetworkPlayerId>
    {
        private readonly List<NetworkPlayerId> _list;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NetworkPlayerList(List<NetworkPlayerId> list) => _list = list;

        public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _list?.Count ?? 0; }
        public NetworkPlayerId this[int index] { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _list[index]; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public List<NetworkPlayerId>.Enumerator GetEnumerator() => (_list ?? Empty).GetEnumerator();

        IEnumerator<NetworkPlayerId> IEnumerable<NetworkPlayerId>.    GetEnumerator() => GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private static readonly List<NetworkPlayerId> Empty = new();
    }

    // Players and the connections to them: their statistics, the game's own bytes sent over them, and the object a
    // player drives.
    public sealed partial class NetworkSandbox
    {
        /// <summary>Traffic and RTT on the connection to <paramref name="peer"/>; all zero without one.</summary>
        public NetworkPeerStats GetStats(NetworkPlayerId peer)
        {
            long conn = ConnectionForPeer(peer);
            if (conn == NetickWorld.InvalidConnection)
                return default;
            NetickConnectionStats s = World.ConnectionStats(conn);
            float msPerTick = 1000f / TickRate, kbPerTick = TickRate / 1024f;
            return new NetworkPeerStats
            {
                RttMs         = s.RttTicks * msPerTick,
                JitterMs      = s.RttJitterTicks * msPerTick,
                InKBps        = s.AvgBytesInPerTick * kbPerTick,
                OutKBps       = s.AvgBytesOutPerTick * kbPerTick,
                InPacketLoss  = s.InLoss,
                OutPacketLoss = s.OutLoss,
                TickTime      = s.RemoteTickSeconds
            };
        }

        /// <summary>RTT in seconds to the session host; 0 on it, or without that connection.</summary>
        public double RTT => TryGetHostStats(out NetickConnectionStats s) ? s.RttTicks / (double)TickRate : 0.0;

        /// <summary>0 to 1: the share of packets lost from the session host, or to it; 0 on it, or without that connection.</summary>
        public float InPacketLoss  => TryGetHostStats(out NetickConnectionStats s) ? s.InLoss : 0f;
        public float OutPacketLoss => TryGetHostStats(out NetickConnectionStats s) ? s.OutLoss : 0f;

        /// <summary>Traffic over every connection, in kilobytes per second.</summary>
        public float InKBps  => TotalBytesPerTick(incoming: true) * TickRate / 1024f;
        public float OutKBps => TotalBytesPerTick(incoming: false) * TickRate / 1024f;

        private bool TryGetHostStats(out NetickConnectionStats stats)
        {
            long link = IsRunning ? SessionHostLink : NetickWorld.InvalidConnection;
            stats = link != NetickWorld.InvalidConnection ? World.ConnectionStats(link) : default;
            return link != NetickWorld.InvalidConnection;
        }

        private float TotalBytesPerTick(bool incoming)
        {
            float sum    = 0f;
            int   cursor = 0;
            while (IsRunning && _conns.NextConnection(ref cursor, out _, out _, out long conn))
                sum += incoming ? World.ConnectionStats(conn).AvgBytesInPerTick : World.ConnectionStats(conn).AvgBytesOutPerTick;
            return sum;
        }

        private long SessionHostLink => IsSessionHost ? NetickWorld.InvalidConnection
                                      : _hostConn != NetickWorld.InvalidConnection ? _hostConn
                                      : HasWorld && World.IsValidEntity(_members) ? ConnectionFor(World.StateOwner(_members).Native) : NetickWorld.InvalidConnection;

        private void SampleMonitor(long began)
        {
            int ticks = _sim.TicksThisFrame;
            if (ticks > 0)
            {
                float perTick = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - began) / (double)System.Diagnostics.Stopwatch.Frequency / ticks);
                Monitor.TickTime.Add(perTick);
                World.SetTickSeconds(perTick);
            }

            if (_sim.RolledBackThisFrame)
                Monitor.Resimulations.Add(ResimulationCount);
            long                  link        = SessionHostLink;
            Tick                  tick        = link != NetickWorld.InvalidConnection ? World.ConnectionTick(link) : Tick.Invalid;
            NetickConnectionStats hostStats   = default;
            bool                  gotHostStat = false;
            if (tick.IsValid && tick != _serverSampleTick)
            {
                _serverSampleTick = tick;
                hostStats         = World.ConnectionStats(link);
                gotHostStat       = true;
                Monitor.HostReported(in hostStats, TickRate);
            }

            if (ticks > 0 && _conns.Count > 0)
            {
                float kbPerTick = TickRate / 1024f;
                if (_conns.Count == 1 && gotHostStat)
                    Monitor.TrafficReported(hostStats.AvgBytesInPerTick * kbPerTick, hostStats.AvgBytesOutPerTick * kbPerTick);
                else
                {
                    float inSum = 0f, outSum = 0f;
                    int cursor = 0;
                    while (_conns.NextConnection(ref cursor, out _, out _, out long conn))
                    {
                        NetickConnectionStats s = World.ConnectionStats(conn);
                        inSum  += s.AvgBytesInPerTick;
                        outSum += s.AvgBytesOutPerTick;
                    }

                    Monitor.TrafficReported(inSum * kbPerTick, outSum * kbPerTick);
                }
            }
        }

        private Tick _serverSampleTick = Tick.Invalid;

        /// <summary>Send the game's bytes to a directly connected peer, never relayed. Reliable data arrives in order with other reliable
        /// traffic; unreliable may not. False without a connection, or with a full reliable queue.</summary>
        public unsafe bool SendData(NetworkPlayerId peer, ReadOnlySpan<byte> data, bool reliable = true)
        {
            long conn = IsRunning ? ConnectionForPeer(peer) : NetickWorld.InvalidConnection;
            if (conn == NetickWorld.InvalidConnection)
                return false;
            if (data.Length + SystemHeader > Rpc.ReliableLimit)
                throw new ArgumentException($"Data is limited to {Rpc.ReliableLimit - SystemHeader} bytes.", nameof(data));
            Span<byte> message = _partOut.Resize(data.Length + SystemHeader);
            WriteSystemHeader(_partOut.Ptr, UserData);   // the receiver's bytes start on a word
            data.CopyTo(message.Slice(SystemHeader));
            NetickSendResult result = reliable
                ? World.SendReliable(conn, peer.Native, message)
                : World.SendMessage(conn, peer.Native, NetickDelivery.Unreliable, message, 0);
            return result == NetickSendResult.Queued;
        }

        // The game's choice while this peer has it, else the IsPlayerObject the player input-owns. Choices are session state: the host's
        // member table, or in peer-to-peer the peer's presence.

        private readonly Dictionary<NetworkPlayerId, NetworkObject> _playerObjects = new();
        private (uint id, uint generation)                          _ownChoice;

        /// <summary><paramref name="peer"/>'s player object: <see cref="SetPlayerObject"/>'s choice while this peer has it, else the
        /// <see cref="NetworkObject.IsPlayerObject"/> it input-owns; null if none.</summary>
        public NetworkObject GetPlayerObject(NetworkPlayerId peer) => TryGetChosen(peer, out NetId chosen) && TryGetObject(chosen, out NetworkObject obj) ? obj
                                                                    : _playerObjects.TryGetValue(peer, out NetworkObject marked) ? marked : null;

        public bool TryGetPlayerObject(NetworkPlayerId peer, out NetworkObject obj) => (obj = GetPlayerObject(peer)) != null;

        /// <summary>Make <paramref name="obj"/> <paramref name="peer"/>'s player object everywhere, over the marked one; null reverts. The session
        /// host chooses for all (each peer for itself in peer-to-peer). Without the chosen object here, the marked one is found.</summary>
        public void SetPlayerObject(NetworkPlayerId peer, NetworkObject obj)
        {
            if (!IsRunning)
                throw new InvalidOperationException("The sandbox is not running.");
            if (!peer.IsValid || peer.Native >= (uint)MaxPeerIds)
                throw new ArgumentOutOfRangeException(nameof(peer), $"{peer} is not a peer id of this session.");
            if (obj != null && (obj.Sandbox != this || !obj.IsValid || obj.Id < 0))
                throw new ArgumentException($"'{obj.name}' is not spawned in this sandbox.", nameof(obj));
            uint id = obj != null ? (uint)obj.Id : 0u, generation = obj != null ? obj.NetId.Generation : 0u;
            if (UsesPresences)
            {
                if (!IsPlayer || peer != LocalPeer)
                    throw new InvalidOperationException("In a peer-to-peer session each peer chooses its own player object.");
                _ownChoice = (id, generation);
                WriteOwnChoice();
                return;
            }

            if (!World.IsValidEntity(_members) || !World.IsStateOwner(_members))
                throw new InvalidOperationException("Only the session host chooses player objects in a host-client session.");
            NetickMembers.SetChoice(MembersToWrite(), peer.Native, id, generation);
        }

        // Peer-to-peer sessions carry each peer's choice in its own presence; others in the member table.
        private bool UsesPresences => StartMode == NetworkStartMode.Peer;

        private unsafe bool TryGetChosen(NetworkPlayerId peer, out NetId chosen)
        {
            chosen = default;
            if (!IsRunning || !HasWorld || !peer.IsValid || peer.Native >= (uint)MaxPeerIds)
                return false;
            uint index = 0, generation = 0;
            if (UsesPresences)
            {
                NetickEntityId presence = peer.Native == Self ? _presence : HasPresence(peer.Native) ? _presences[peer.Native] : default;
                uint*          choice   = World.IsValidEntity(presence) ? (uint*)World.StatePtr(presence) : null;
                if (choice != null)
                    (index, generation) = (choice[0], choice[1]);
            }
            else
            {
                NetickMember row = Member(peer.Native);
                (index, generation) = (row.ChoiceIndex, row.ChoiceGeneration);
            }

            chosen = index != 0 ? NetIdOf(index, generation) : default;
            return index != 0;
        }

        private unsafe void WriteOwnChoice()
        {
            uint* p = World.IsValidEntity(_presence) ? (uint*)World.StatePtr(_presence) : null;
            if (p != null)
                (p[0], p[1]) = _ownChoice;
        }

        /// <summary>The behaviour of type T on <paramref name="peer"/>'s player object; null without one.</summary>
        public T GetPlayerObject<T>(NetworkPlayerId peer) where T : NetworkBehaviour => GetPlayerObject(peer)?.GetBehaviour<T>();

        public bool TryGetPlayerObject<T>(NetworkPlayerId peer, out T behaviour) where T : NetworkBehaviour => (behaviour = GetPlayerObject<T>(peer)) != null;

        internal bool HasLivePlayerObject(NetworkPlayerId peer) => _playerObjects.TryGetValue(peer, out NetworkObject obj) && obj.Alive && !obj.Retiring;

        /// <summary>This peer's own player object.</summary>
        public NetworkObject GetLocalPlayerObject() => GetPlayerObject(LocalPeer);

        public T GetLocalPlayerObject<T>() where T : NetworkBehaviour => GetPlayerObject<T>(LocalPeer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetLocalPlayerObject(out NetworkObject obj) => TryGetPlayerObject(LocalPeer, out obj);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetLocalPlayerObject<T>(out T behaviour) where T : NetworkBehaviour => TryGetPlayerObject(LocalPeer, out behaviour);

        internal void TrackInputOwner(NetworkObject obj, NetworkPlayerId previousInputOwner, NetworkPlayerId inputOwner)
        {
            _sim.TrackDriver(obj, inputOwner);
            if (!obj.IsPlayerObject)
                return;
            if (previousInputOwner.IsValid && _playerObjects.TryGetValue(previousInputOwner, out NetworkObject was) && ReferenceEquals(was, obj))
                _playerObjects.Remove(previousInputOwner);
            if (inputOwner.IsValid)
                _playerObjects[inputOwner] = obj;
            obj.PlayerOf = inputOwner;
        }

        // The session host's member table (NetickMembers): per peer id its identity, play, spectate or kick state, and player object. It hands out
        // ids and kicks; clients learn joins from it. A P2P peer declares itself with a presence entity, so what it spawns travels with it,
        // and mesh peers tell a join when it arrives.

        private const int MaxKickData = NetickControl.MaxData;

        private NetickEntityId                  _members;        // the table; written only by the session host
        private bool[]                          _shownPlayers;
        private bool[]                          _shownKicked;
        private bool                            _inSession;
        private NetickEntityId                  _presence;
        private NetickEntityId[]                _presences;
        private readonly Dictionary<uint, uint> _presencePeers   = new();
        private NativeBytes                     _kickData;
        private bool                            _membershipDirty = true;
        private bool                            _ownObjectsStarted;
        private int[]                           _tableSeen;
        private bool                            _tableSeenValid;

        /// <summary>The players in the session: every member but a dedicated server and spectators.</summary>
        public int PlayerCount { get; private set; }

        /// <summary>The peer ids of the session's players, lowest first. It changes as players join and leave, so a loop over it must
        /// not make one join or leave.</summary>
        public NetworkPlayerList Players { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new(_players); }

        private readonly List<NetworkPlayerId> _players = new();

        /// <summary>Fill <paramref name="players"/> with the peer ids of the session's players, lowest first.</summary>
        public void GetPlayers(List<NetworkPlayerId> players)
        {
            players.Clear();
            players.AddRange(_players);
        }

        /// <summary>Whether <paramref name="peer"/> is one of the session's players.</summary>
        public bool HasPlayer(NetworkPlayerId peer) => _shownPlayers != null && peer.IsValid && peer.Id < _shownPlayers.Length && _shownPlayers[peer.Id];

        /// <summary>The identity <paramref name="peer"/> joined with; 0 when it is not a member.</summary>
        public ulong IdentityOf(NetworkPlayerId peer)
        {
            NetickMember row = peer.IsValid ? Member(peer.Native) : default;
            return row.IsPresent ? row.Identity : 0;
        }

        // The table's rows for one pass, empty without one; refetch after a game callback, which can move state.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ReadOnlySpan<int> MembersTable() => MaxPeerIds > 0 && HasWorld ? NetickMembers.Read(World, _members) : default;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Span<int> MembersToWrite() => MaxPeerIds > 0 && HasWorld ? NetickMembers.Write(World, _members) : default;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NetickMember Member(uint peer) => NetickMembers.Get(MembersTable(), peer);

        private void BeginMembership()
        {
            if (!IsSessionHost || IsReplaySandbox || MaxPeerIds <= 0 || World.IsValidEntity(_members))
                return;
            _members = NetickMembers.Create(World, MaxPeerIds, EntityTypes.Membership);
            if (!World.IsValidEntity(_members))
                throw new InvalidOperationException("[Netick] could not create the member table (MaxEntities).");
            WriteMember(Self, Identity, IsPlayer ? Playing : NetickMemberFlags.Present);
            int cursor = 0;
            while (_conns.NextConnection(ref cursor, out int connection, out uint peer, out long conn))
                WriteMember(peer, _conns.IdentityOf(connection), MemberPlays(peer, conn) ? Playing : NetickMemberFlags.Present);
        }

        private void AdmitMember(uint peer, ulong identity, bool spectates)
        {
            NetickMember row  = Member(peer);
            bool         back = row.IsPresent && row.Identity == identity;
            WriteMember(peer, identity, back ? row.Flags : spectates ? Spectating : NetickMemberFlags.Present);
        }

        private const NetickMemberFlags Playing = NetickMemberFlags.Present | NetickMemberFlags.Player, Spectating = NetickMemberFlags.Present | NetickMemberFlags.Spectator;

        private bool MemberPlays(uint peer, long conn) => UsesPresences ? HasPresence(peer) : World.ConnectionTick(conn).IsValid;

        /// <summary>On the session host: a member plays in the table once it has joined, so its objects go out with the row that says it did.</summary>
        private void MarkPlayingMembers()
        {
            if (!World.IsValidEntity(_members) || !World.IsStateOwner(_members))
                return;
            ReadOnlySpan<int> table  = MembersTable();
            int               cursor = 0;
            while (_conns.NextConnection(ref cursor, out _, out uint peer, out long conn))
            {
                NetickMember row = NetickMembers.Get(table, peer);
                if (row.IsPresent && !row.IsPlayer && !row.IsSpectator && MemberPlays(peer, conn))
                {
                    WriteMember(peer, row.Identity, Playing);
                    table = MembersTable();
                }
            }
        }

        /// <summary>A P2P peer declares itself before its join callbacks, so what they spawn travels with its presence.</summary>
        private void BeginPresence()
        {
            if (StartMode != NetworkStartMode.Peer || World.IsValidEntity(_presence) || !(IsSessionHost || _inSession) || OwnJoinHeld)
                return;
            _presence = World.CreateEntity(8, EntityTypes.Presence, 0);   // the chosen player object: id, generation
            if (!World.IsValidEntity(_presence))
                LogError("This peer could not declare itself to the session (MaxEntities).");
            else
                WriteOwnChoice();
        }

        internal void OnPresenceEntity(NetickEntityId entity)
        {
            uint peer = World.StateOwner(entity).Native;
            if (peer >= (uint)MaxPeerIds)
                return;
            _presences                   ??= new NetickEntityId[MaxPeerIds];
            _presences[peer]             = entity;
            _presencePeers[entity.Index] = peer;
            _membershipDirty             = true;
        }

        internal void OnPresenceEntityGone(NetickEntityId entity, int type)
        {
            if (type != EntityTypes.Presence || !_presencePeers.Remove(entity.Index, out uint peer))
                return;
            if (_presences != null && peer < (uint)_presences.Length && _presences[peer].Equals(entity))
            {
                _presences[peer] = default;
                _membershipDirty = true;
            }
        }

        private bool HasPresence(uint peer) => _presences != null && peer < (uint)_presences.Length && World.IsValidEntity(_presences[peer]);

        internal void OnMembershipEntity(NetickEntityId entity) => _members = World.IsStateOwner(_members) ? _members : entity;

        internal void OnMembershipEntityGone(NetickEntityId entity) => _members = _members.Equals(entity) ? default : _members;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteMember(uint peer, ulong identity, NetickMemberFlags flags) => NetickMembers.Set(MembersToWrite(), peer, identity, flags);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ClearMember(uint peer) => NetickMembers.Clear(MembersToWrite(), peer);

        /// <summary>Kicks and leaves, after the packets, while a departing player's objects are still there.</summary>
        internal void TellLeaves()
        {
            if (!IsSessionHost && HasWorld && World.IsValidEntity(_members))
            {
                NetworkPlayerId host = World.StateOwner(_members);
                if (host.IsValid)
                    _session.ClaimedBy(host.Native);
            }

            ExpireAwaitedMembers();
            UpdateMembership(joins: false);
        }

        /// <summary>Joins, once the frame's objects started; not while proxies wait for their scene.</summary>
        internal void TellJoins()
        {
            if (_scenes.DeferProxies)
                return;
            TellBecameHost();
            BeginPresence();
            MarkPlayingMembers();
            UpdateMembership(joins: true);
        }

        /// <summary>A host or peer hears of its own player once its starting objects started, at its first tick's end.</summary>
        private bool OwnJoinHeld
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !_ownObjectsStarted && StartMode != NetworkStartMode.Client && !IsReplaySandbox;
        }

        internal void TellOwnJoin()
        {
            if (_ownObjectsStarted || !IsStarted)
                return;
            bool held = OwnJoinHeld;
            _ownObjectsStarted = true;
            if (!held)
                return;
            _membershipDirty = true;
            TellJoins();
        }

        private bool TellsFromLinks => StartMode == NetworkStartMode.Peer;

        private bool Plays(uint peer, in NetickMember row)
        {
            if (peer == Self && (OwnJoinHeld || StartMode == NetworkStartMode.Peer))
                return !OwnJoinHeld && (IsSessionHost || _inSession);
            return !TellsFromLinks ? row.IsPlayer : TryGetMemberLink(peer, out _) && HasPresence(peer);
        }

        /// <summary>A direct connection to a player closed: told before its objects follow their policy. True if told.</summary>
        private bool TellLeft(uint peer)
        {
            if ((!TellsFromLinks && !IsSessionHost) || _shownPlayers == null || peer >= (uint)_shownPlayers.Length || !_shownPlayers[peer])
                return false;
            Show(peer, false);
            return true;
        }

        private void TellSessionOver()
        {
            for (uint p = 0; _shownPlayers != null && p < (uint)_shownPlayers.Length; p++)
                if (_shownPlayers[p])
                    Show(p, false);
        }

        private void Show(uint peer, bool playing)
        {
            _shownPlayers[peer] = playing;
            PlayerCount         += playing ? 1 : -1;
            var id = new NetworkPlayerId((int)peer);
            int at = 0;
            while (at < _players.Count && _players[at].Id < id.Id)
                at++;
            if (playing)
                _players.Insert(at, id);
            else if (at < _players.Count && _players[at] == id)
                _players.RemoveAt(at);
            if (playing)
                Events.PlayerJoined(id);
            else
                Events.PlayerLeft(id);
        }

        private void UpdateMembership(bool joins)
        {
            if (MaxPeerIds <= 0)
                return;
            _shownPlayers ??= new bool[MaxPeerIds];
            _shownKicked  ??= new bool[MaxPeerIds];
            ReadOnlySpan<int> table = MembersTable();
            _membershipDirty |= TableChanged(table);
            if (!_membershipDirty)
                return;
            if (joins)
                _membershipDirty = false;   // a callback below that changes something marks it again
            for (int p = 0; _shownPlayers != null && _shownKicked != null && HasWorld && p < _shownPlayers.Length; p++)
            {
                NetickMember row    = NetickMembers.Get(table, (uint)p);
                bool         kicked = row.IsKicked;
                if (kicked != _shownKicked[p])
                {
                    _shownKicked[p] = kicked;
                    if (kicked && !IsSessionHost)
                    {
                        DropKicked((uint)p);
                        if (_shownPlayers == null || !HasWorld)
                            return;
                        table = MembersTable();
                        row   = NetickMembers.Get(table, (uint)p);
                    }
                }

                bool now = Plays((uint)p, row);
                if (now != _shownPlayers[p] && (joins || !now))
                {
                    Show((uint)p, now);
                    table = MembersTable();
                }
            }
        }

        private bool TableChanged(ReadOnlySpan<int> table)
        {
            if (table.IsEmpty)
            {
                bool had = _tableSeenValid;
                _tableSeenValid = false;
                return had;
            }

            ReadOnlySpan<int> now = table.Slice(0, Math.Min(table.Length, MaxPeerIds * NetickMembers.RowWords));
            if (_tableSeenValid && now.SequenceEqual(_tableSeen))
                return false;
            if (_tableSeen == null || _tableSeen.Length != now.Length)
                _tableSeen = new int[now.Length];
            now.CopyTo(_tableSeen);
            _tableSeenValid = true;
            return true;
        }

        /// <summary>This client watches: no input, no spawns, only RPCs whose source is <see cref="RpcPeers.Everyone"/>. Started as one
        /// (<see cref="Network.StartAsSpectator(INetworkTransport, int, IReadOnlyList{NetworkObject}, NetickConfig, UnityEngine.GameObject)"/>) or made one.</summary>
        public bool IsSpectator => HasWorld && !_awaitingPeerId && Member(Self) is { IsPresent: true } row ? row.IsSpectator : _launch is { Spectate: true };

        /// <summary>Whether <paramref name="peer"/> is in the session as a spectator.</summary>
        public bool IsSpectating(NetworkPlayerId peer) => HasWorld && peer.IsValid && Member(peer.Native).IsSpectator;

        /// <summary>Fill <paramref name="spectators"/> with the peer ids of the session's spectators, lowest first.</summary>
        public void GetSpectators(List<NetworkPlayerId> spectators)
        {
            spectators.Clear();
            for (int p = 0; HasWorld && p < MaxPeerIds; p++)
                if (Member((uint)p).IsSpectator)
                    spectators.Add(new NetworkPlayerId(p));
        }

        /// <summary>[Server] Switch a member between player and spectator in place (a client asks, by RPC say). Everyone sees OnPlayerLeft, with its
        /// objects following <see cref="NetworkObject.InputOwnerLeave"/>, or OnPlayerJoined, as for a real leave or join.</summary>
        public void SetSpectator(NetworkPlayerId peer, bool spectator)
        {
            if (!IsServer)
                throw new InvalidOperationException("Only the server of a host-client session makes a member a spectator or a player.");
            if (peer == LocalPeer)
                throw new ArgumentException("The server itself cannot spectate.", nameof(peer));
            NetickMember row = peer.IsValid ? Member(peer.Native) : default;
            if (!row.IsPresent || row.IsSpectator == spectator)
                return;
            if (!spectator)
            {
                WriteMember(peer.Native, row.Identity, NetickMemberFlags.Present);
                return;
            }

            WriteMember(peer.Native, row.Identity, Spectating);
            NetickMembers.SetChoice(MembersToWrite(), peer.Native, 0, 0);
            TellLeft(peer.Native);
            if (!HasWorld)
                return;
            var driven = new List<NetworkObject>();
            _sim.CollectDrivenBy(peer.Native, driven);
            for (int i = 0; i < driven.Count; i++)
            {
                NetworkObject o = driven[i];
                if (!o.Alive)
                    continue;
                if (o.InputOwnerLeave == NetickInputOwnerLeave.Destroy && !o.IsNested)
                    Destroy(o);
                else
                    o.SetInputOwner(NetworkPlayerId.Invalid);
                o.InvokeInputOwnerLeft();
            }
        }

        /// <summary>[Session host] Remove a member: all close their connections to it as Kicked, and it reads <paramref name="data"/> (up to 512
        /// bytes) with <see cref="TryGetKickData"/>. It may rejoin. False if not a member.</summary>
        public bool Kick(NetworkPlayerId peer, ReadOnlySpan<byte> data = default)
        {
            if (!IsSessionHost)
                throw new InvalidOperationException("Only the session host can kick a member.");
            if (peer == LocalPeer)
                throw new ArgumentException("The session host cannot kick itself.", nameof(peer));
            if (data.Length > MaxKickData)
                throw new ArgumentException($"A kick carries at most {MaxKickData} bytes.", nameof(data));
            if (!peer.IsValid)
                return false;
            uint         id     = peer.Native;
            NetickMember row    = Member(id);
            bool         member = row.IsPresent;
            if (member)
                WriteMember(id, row.Identity, NetickMemberFlags.Kicked);
            // Each connection to it is told, and stays open until the member has read the kick.
            ConfigureConnections();
            member |= _conns.Kick(id, data);
            FlushConnections();
            return member;
        }

        /// <summary>On a member the session host kicked with bytes: true, and those bytes. False otherwise.</summary>
        public bool TryGetKickData(out ReadOnlySpan<byte> data) => !(data = _kickData.Span).IsEmpty;

        private void KickedOut(ReadOnlySpan<byte> data)
        {
            _kickData.Set(data);
            LogWarning("Kicked from the session by its host.");
            _resetRequested |= StaysAfterSession;
        }

        private void DropKicked(uint peer)
        {
            ConfigureConnections();
            _conns.Drop(peer, NetickDisconnectReason.Kicked, applyLeave: true);
            FlushConnections();
        }

        private bool TryGetMemberLink(uint peer, out int connectionId) => _conns.TryGetTransportFor(peer, out connectionId);

        private void SayGoodbye()
        {
            _conns.Leave();
            FlushConnections();
        }

        private bool _awaitingPeerId;
        private bool _derivedName;

        /// <summary>Who this member is across connections: the launch Identity, else the transport's platform id, else a made-up token.</summary>
        public ulong Identity { get; private set; }

        private static unsafe ulong IdentityFor(SandboxLaunchData d)
        {
            if (d.Identity != 0)
                return d.Identity;
            if (d.Transport is ITransportIdentity platform && platform.LocalIdentity != 0)
                return platform.LocalIdentity;
            ulong     token  = 0;
            using var random = RandomNumberGenerator.Create();
            while (token == 0)
                random.GetBytes(new Span<byte>(&token, sizeof(ulong)));
            return token;
        }

        /// <summary>The world's peer id is fixed when it is made, and nothing has used this one yet: make it again with the id the session host gave.</summary>
        private void AdoptPeerId(uint peer, uint epoch = 0)
        {
            _awaitingPeerId = false;
            NetickConfigData cfg = CoreConfig;
            cfg.LocalPeer = peer;
            if (epoch > 0 && epoch <= LaterOccupancies && epoch > cfg.LocalEpoch)
                cfg.LocalEpoch = epoch;
            _sim.ReleaseInputs();
            World.Dispose();
            CoreConfig       = cfg;
            World            = new NetickWorld(in cfg);
            _membershipDirty = true;
            RegisterTypes(in cfg);
            Rpc = new RpcDispatcher(this, in cfg);
            if (_derivedName)
            {
                _name           = $"{Mode} (peer {LocalPeer})";
                gameObject.name = $"Netick Sandbox — {Name}";
            }

            LogLifecycle($"The session host gave this sandbox peer id {peer}.");
            RecordOnStart();
        }

        internal void CheckHasPeerId()
        {
            if (IsAwaitingSession)
                throw new InvalidOperationException("This sandbox has no session yet: it takes its server's settings when it connects; " +
                                                    "spawn and record once it is connected (IsConnected, OnPeerConnected).");
            if (_awaitingPeerId)
                throw new InvalidOperationException("This sandbox is waiting for the session host to give it a peer id; " +
                                                    "spawn and record once it is connected (IsConnected, OnPeerConnected).");
        }
    }
}
