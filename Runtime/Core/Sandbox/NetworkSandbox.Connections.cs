using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    /// <summary>Why a connection to a peer closed.</summary>
    public enum NetworkDisconnectReason
    {
        /// <summary>The connection dropped, or the peer stopped without saying goodbye.</summary>
        Lost,
        /// <summary>The peer left the session.</summary>
        Left,
        /// <summary>The session host removed the peer from the session, or this peer, or the connection broke the protocol.</summary>
        Kicked
    }

    // Connections: admission through the compatibility handshake, transport I/O, peer lookup, connection diagnostics,
    // the platform rooms a session can live in, and host migration.
    public sealed partial class NetworkSandbox
    {
        /// <summary>Transport connections admitted as Netick peers.</summary>
        public int ConnectionCount => _conns.Count;

        /// <summary>The most recent compatibility failure, or Compatible when none has occurred.</summary>
        public NetickCompatibilityResult LastCompatibilityError { get; private set; }

        /// <summary>Seconds allowed for compatibility admission after a connection opens. Non-positive disables the deadline.</summary>
        public float CompatibilityTimeoutSeconds { get; set; } = 5f;

        /// <summary>Dial a server or host after starting, through an <see cref="INetworkDialer"/> transport; admitted like any connection.
        /// A peer reaches its room's members through the room (<see cref="Reconnect"/>).</summary>
        public void Connect(string address, int port)
        {
            if (_given is not INetworkDialer dialer)
                throw new InvalidOperationException("This sandbox's transport cannot dial.");
            if (StartMode == NetworkStartMode.Peer)
                throw new InvalidOperationException("A peer reaches the members of its room through the room: Reconnect joins its session again.");
            StopRetrying();
            _rejoin   = default;
            _lastDial = (address, port);
            if (IsLeaving || _resetRequested)
            {
                _dialAfterReset = (address, port);   // the ending session restarts the transport: dial after it
                return;
            }

            _kickData.Free();
            dialer.Connect(address, port);
        }

        /// <summary><see cref="Connect(string, int)"/>, connecting with <paramref name="connectionData"/> (<see cref="SetConnectionData"/>).</summary>
        public void Connect(string address, int port, ReadOnlySpan<byte> connectionData)
        {
            SetConnectionData(connectionData);
            Connect(address, port);
        }

        /// <summary>The bytes this peer connects with, which a server or host reads in OnConnectRequest.</summary>
        public ReadOnlySpan<byte> ConnectionData => _conns.ConnectionData;

        /// <summary>Bytes (up to 512) sent with each connection opened from now on: a password, ticket or account token.</summary>
        public void SetConnectionData(ReadOnlySpan<byte> data) => _conns.SetConnectionData(data);

        /// <summary>The bytes a server refused this peer with (<see cref="NetworkConnectionRequest.Refuse"/>), if it did.</summary>
        public bool TryGetConnectionRefusalData(out ReadOnlySpan<byte> data)
        {
            data = _refusalData.Span;
            return !data.IsEmpty;
        }

        internal const int MaxConnectionData = NetickControl.MaxData;

        /// <summary>Leave the session: members report <see cref="NetworkDisconnectReason.Left"/>, not Lost. Within a second a client or peer is
        /// running again with no session or objects; a server or host shuts down. A member of a room stays out of the room's session until
        /// <see cref="Reconnect"/>; a client without one dials with <see cref="Connect(string, int)"/>.</summary>
        public void Leave()
        {
            if (!IsRunning || IsLeaving)
                return;
            StopRetrying();
            if (_transport == null || _conns.Count == 0)
            {
                SessionEnded();
                return;
            }

            SayGoodbye();
            _leaveBy = _frameTime + LeaveSeconds;
        }

        /// <summary><see cref="Leave"/> was called and the session has not ended yet.</summary>
        public bool IsLeaving => _leaveBy > 0;

        private const double LeaveSeconds = 1.0;
        private double       _leaveBy;

        private bool StaysAfterSession => StartMode is NetworkStartMode.Client or NetworkStartMode.Peer;

        private void SessionEnded()
        {
            if (!StaysAfterSession)
                Shutdown();
            else if (_inFrame)
                _resetRequested = true;
            else
                ResetSession();
        }

        private void ResetSession()
        {
            _resetRequested = false;
            _leaveBy        = 0;
            var scripts = new List<NetickBehaviour>();
            _sim.GetAttached(scripts);
            Attempt(static sb =>
            {
                sb.TellSessionOver();
                sb.Objects.Clear();
                sb.LocalBodies.Clear();
                if (sb.HasWorld)
                    sb._sim.TeardownObjects(despawned: true);
            });
            Attempt(static sb =>
            {
                sb._transport?.Stop();
                sb.Recorder.Release();
                sb.Replay.Close();
                sb.ReleaseTransfers();
                sb._sim.ReleaseInputs();
                sb.World.Dispose();
                sb.World = default;
                sb.Rpc   = null;
                sb._scenes?.Shutdown();
                sb._scenes = null;
                sb.ClearSession();
            });
            _outOfRoom  = (StartMode == NetworkStartMode.Peer || Room != null) && !_rejoinRoom;
            _rejoinRoom = false;
            _resuming   = true;
            _occupancy++;
            try
            {
                Init(_launch, IsPrimary);
            }
            catch (Exception e)
            {
                LogException(e);
                FailedToResume();
                return;
            }
            finally
            {
                _resuming = false;
            }

            _resetRequested = false;   // the old links' last callbacks, if any, are the old session's
            _leaveBy        = 0;
            foreach (NetickBehaviour script in scripts)
                if (script != null)
                    AttachBehaviour(script, script.Resimulates);
            bool retry = _retryAfterReset;
            _retryAfterReset = false;
            if (_dialAfterReset.address != null)
            {
                var (address, port) = _dialAfterReset;
                _dialAfterReset     = default;
                Connect(address, port);
            }
            else if (retry)
                ScheduleRetry(1);
        }

        private (string address, int port) _dialAfterReset;

        /// <summary>Client: times to redial after losing the server (not after leaving, a kick or refusal): first after
        /// <see cref="ReconnectDelaySeconds"/>, the wait doubling each time. 0 never redials.</summary>
        public int ReconnectAttempts { get; set; }

        /// <summary>Seconds before the first of the <see cref="ReconnectAttempts"/>; each next waits twice as long, up to 30.</summary>
        public float ReconnectDelaySeconds { get; set; } = 1f;

        /// <summary>Redialing a lost server (<see cref="ReconnectAttempt"/>: which time). False once back or given up, as OnConnectFailed sees.</summary>
        public bool IsReconnecting => _retryAttempt > 0;

        /// <summary>Which of the <see cref="ReconnectAttempts"/> is under way, from 1; 0 when none is.</summary>
        public int ReconnectAttempt => _retryAttempt;

        /// <summary>Rejoin the session: a member of a room (every peer is one) through the room, which connects it to its members; a client
        /// without one dials its last server. In a session, it leaves first.</summary>
        public void Reconnect()
        {
            if (!StaysAfterSession)
                throw new InvalidOperationException("Only a client or a peer reconnects: a server's session is the sandbox.");
            if (StartMode == NetworkStartMode.Peer || Room != null)
            {
                _rejoinRoom = true;   // the next session joins the room's
                if (IsConnected)
                    Leave();
                else if (!IsLeaving && !_resetRequested)
                {
                    (_outOfRoom, _rejoinRoom) = (false, false);
                    JoinRoom();
                }

                return;
            }

            var (address, port) = RejoinTarget;
            if (address == null)
                throw new InvalidOperationException("This sandbox has not been in a session to reconnect to.");
            if (IsConnected)
                Leave();
            Connect(address, port);
        }

        private (string address, int port) _rejoin;
        private (string address, int port) _lastDial;
        private int                        _retryAttempt;
        private double                     _retryDueAt;
        private bool                       _retryAfterReset;

        private const float MaxRetryDelaySeconds = 30f;

        internal static double RetryDelay(int attempt, float firstDelaySeconds)
            => Math.Min(MaxRetryDelaySeconds, firstDelaySeconds * (1 << Math.Min(attempt - 1, 16)));

        private (string address, int port) RejoinTarget => _rejoin.address != null ? _rejoin : _lastDial;

        private void RememberSessionHost(int connectionId)
        {
            if (_addresses.TryGetValue(connectionId, out string address))
                _rejoin = (address, 0);
            StopRetrying();
        }

        private void StopRetrying() => (_retryAttempt, _retryDueAt, _retryAfterReset) = (0, 0, false);

        private void ScheduleRetry(int attempt) => (_retryAttempt, _retryDueAt) = (attempt, _frameTime + RetryDelay(attempt, ReconnectDelaySeconds));

        private bool RetryDue()
        {
            if (_retryDueAt <= 0 || _frameTime < _retryDueAt)
                return false;
            _retryDueAt = 0;
            return true;
        }

        private void Redial()
        {
            var (address, port) = RejoinTarget;
            LogLifecycle($"Reconnecting, attempt {_retryAttempt} of {ReconnectAttempts}.");
            try
            {
                ((INetworkDialer)_given).Connect(address, port);
            }
            catch (Exception e)
            {
                LogException(e);
                StopRetrying();
            }
        }

        private void RetryFailed(ConnectionFailedReason reason)
        {
            if (!IsReconnecting)
                return;
            if (_retryAttempt < ReconnectAttempts && reason is ConnectionFailedReason.Timeout or ConnectionFailedReason.ServerFull)
                ScheduleRetry(_retryAttempt + 1);
            else
            {
                LogLifecycle($"Gave up reconnecting after {_retryAttempt} attempts.");
                StopRetrying();
            }
        }

        private void FailedToResume() => Stop("Stopped: the next session could not start.");

        private void ClearSession()
        {
            _conns.Clear();
            _requests.Clear();
            _addresses.Clear();
            _peerByAddress.Clear();
            _roomOwner        = 0;
            _roomOwnerKnown   = false;
            _roomDialAt       = 0;
            _migratingFrom    = 0;
            _roomDialStopped  = false;
            _sessionHost      = false;
            _hostConn         = NetickWorld.InvalidConnection;
            _hostPeer         = 0;
            _serverDue        = false;
            _serverSampleTick = Tick.Invalid;
            Monitor?.ClearConnectionStats();
            _hostTimelineSeen  = Tick.Invalid;
            _members           = default;
            _shownPlayers      = null;
            _shownKicked       = null;
            _inSession         = false;
            _presence          = default;
            _ownChoice         = default;
            _presences         = null;
            _membershipDirty   = true;
            _ownObjectsStarted = false;
            _tableSeen         = null;
            _tableSeenValid    = false;
            PlayerCount        = 0;
            _players.Clear();
            _presencePeers.Clear();
            _playerObjects.Clear();
            _session.Clear();
            IsStarted = false;
        }

        /// <summary>Current opaque connection handle for a peer, or InvalidConnection.</summary>
        public long ConnectionForPeer(NetworkPlayerId peer) => peer.IsValid ? ConnectionFor(peer.Native) : NetickWorld.InvalidConnection;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long ConnectionFor(uint peer) => _conns.ConnectionFor(peer);

        internal bool DropConnection(NetworkPlayerId peer)
        {
            if (!peer.IsValid || !_conns.TryGetTransportFor(peer.Native, out int link))
                return false;
            _transport.Disconnect(link);
            return true;
        }

        /// <summary>Fill <paramref name="into"/> with (peer, connection-handle) pairs, for statistics.</summary>
        public void GetConnections(List<(NetworkPlayerId peer, long slot)> into)
        {
            into.Clear();
            int cursor = 0;
            while (_conns.NextConnection(ref cursor, out _, out uint peer, out long slot))
                into.Add((NetworkPlayerId.FromNative(peer), slot));
        }

        /// <summary>Smoothed RTT in ms, with the remote's send hold, as pacing sees it; 0 until measured.</summary>
        public float RttMs(long connSlot, out float jitterMs)
        {
            NetickConnectionStats st        = World.ConnectionStats(connSlot);
            float                 msPerTick = 1000f / TickRate;
            jitterMs = st.RttJitterTicks * msPerTick;
            return st.RttTicks * msPerTick;
        }

        /// <summary>Whether a peer receives a custom interest group (from 0): <see cref="BroadPhaseFilter.Custom"/> objects in that group.</summary>
        public void SetGroupInterest(NetworkPlayerId peer, int group, bool interested)
            => SetWorldGroupInterest(peer, InterestManagement.CustomGroup(group), interested);

        internal void SetWorldGroupInterest(NetworkPlayerId peer, int group, bool interested)
        {
            long slot = ConnectionForPeer(peer);
            if (slot != NetickWorld.InvalidConnection)
                World.SetGroupInterest(slot, group, interested);
        }

        /// <summary>Report that a raw transport connection is open.</summary>
        public void TransportConnected(int connectionId)
        {
            ConfigureConnections();
            ulong vouched = _given is ITransportIdentity platform && platform.TryGetRemoteIdentity(connectionId, out ulong id) ? id : 0;
            _conns.Opened(connectionId, _frameTime, vouched);
            FlushConnections();
        }

        /// <summary>Feed a received datagram to the handshake if it is a control datagram, else to the core, using the
        /// current frame arrival time.</summary>
        public void ReceivePacket(int connectionId, ReadOnlySpan<byte> data)
        {
            if (NetickControl.IsControlDatagram(data))
            {
                ConfigureConnections();
                _conns.Received(connectionId, data, _frameTime);
                FlushConnections();
            }
            else if (_conns.TryGetPeer(connectionId, out _, out long slot))
                World.Recv(slot, data, _frameTime);
        }

        /// <summary>Report that a raw or admitted transport connection closed.</summary>
        public void TransportDisconnected(int connectionId)
        {
            ConfigureConnections();
            _conns.Closed(connectionId, _frameTime);
            FlushConnections();
        }

        /// <summary>Report that a connection the transport dialed never opened.</summary>
        public void TransportConnectFailed(ConnectionFailedReason reason) => ConnectFailed(reason);

        private INetworkTransport                                  _transport;   // null in single-player
        private NetickConnections                                  _conns;
        private readonly Dictionary<int, NetworkConnectionRequest> _requests = new();
        private NativeBytes                                        _refusalData;
        private double                                             _frameTime;
        private long                                               _hostConn = NetickWorld.InvalidConnection;
        private uint                                               _hostPeer;
        private bool                                               _flushing;

        private Tick HostTick => _hostConn != NetickWorld.InvalidConnection ? World.ConnectionTick(_hostConn) : Tick.Invalid;

        internal long ServerConnection => IsClient && StartMode == NetworkStartMode.Client ? _hostConn : NetickWorld.InvalidConnection;

        /// <summary>The connections' view of this sandbox (role, world, member table), set before each call: the session can change it.</summary>
        private void ConfigureConnections()
        {
            _conns.Role                = IsServer ? NetickHelloRole.Server : NetickHelloRole.Member;
            _conns.Spectates           = IsSpectator;
            _conns.Approves            = ApprovesConnections;
            _conns.IsServer            = IsServer;
            _conns.IsSessionHost       = IsSessionHost;
            _conns.Preflights          = StartMode == NetworkStartMode.Client;
            _conns.HoldsGreetings      = StartMode == NetworkStartMode.Peer;
            _conns.AwaitingPeerId      = _awaitingPeerId;
            _conns.Self                = Self;
            _conns.Identity            = Identity;
            _conns.ApplicationProtocol = CoreConfig.ApplicationProtocol;
            _conns.TimeoutSeconds      = CompatibilityTimeoutSeconds;
            _conns.MaxPeers            = MaxPeerIds;
            _conns.MaxConnections      = CoreConfig.MaxConnections;
            _conns.World               = World;
            _conns.Members             = _members;
        }

        private bool ConnectSession()
        {
            ConfigureConnections();
            if (HasWorld)
                _conns.SetSessionSettings(SessionSettings.Write(World, _settings, _inputStrides));
            bool admitted = _conns.SessionBegun(World);
            FlushConnections();
            return admitted;
        }

        /// <summary>Carry out the connections' requests: datagrams first, so a close never overtakes its queue, then events, whose callbacks'
        /// calls this same pass carries out.</summary>
        private void FlushConnections()
        {
            if (_flushing)
                return;
            _flushing = true;
            try
            {
                while (true)
                {
                    while (_conns.PopSend(out int connection, out ReadOnlySpan<byte> bytes))
                        _transport?.Send(connection, bytes);
                    if (!_conns.PollEvent(out NetickConnectionEvent e, out ReadOnlySpan<byte> data))
                        return;
                    OnConnectionEvent(in e, data);
                }
            }
            finally
            {
                _flushing = false;
            }
        }

        private void OnConnectionEvent(in NetickConnectionEvent e, ReadOnlySpan<byte> data)
        {
            switch (e.Type)
            {
                case NetickConnectionEventType.Request:
                    Ask(e.Connection, e.Identity, (e.Flags & NetickHelloFlags.Spectates) != 0, data);
                    break;
                case NetickConnectionEventType.Refusing:
                    LogLifecycle($"Connection refused: {e.FailedReason}.");
                    break;
                case NetickConnectionEventType.Connected:
                    Admitted(in e);
                    break;
                case NetickConnectionEventType.Disconnected:
                    Departed(in e);
                    break;
                case NetickConnectionEventType.SettingsArrived:
                    SessionArrived(e.Connection, e.Peer, e.Epoch, data);
                    break;
                case NetickConnectionEventType.PeerIdAssigned:
                    AdoptPeerId(e.Peer, e.Epoch);
                    ConfigureConnections();
                    _conns.PeerIdAdopted(World, e.Peer, e.Connection);
                    break;
                case NetickConnectionEventType.Rejected:
                    CompatibilityRejected(e.Result);
                    break;
                case NetickConnectionEventType.Failed:
                    if (e.FailedReason is ConnectionFailedReason.Refused or ConnectionFailedReason.ServerFull)
                        _refusalData.Set(data);
                    if (e.FailedReason is ConnectionFailedReason.Refused or ConnectionFailedReason.ServerFull or ConnectionFailedReason.Incompatible)
                        _roomDialStopped = true;
                    if (IsRunning)
                        ConnectFailed(e.FailedReason);
                    break;
                case NetickConnectionEventType.Kicked:
                    KickedOut(data);
                    break;
                case NetickConnectionEventType.Close:
                    _requests.Remove(e.Connection);
                    LogClose(in e);
                    _transport?.Disconnect(e.Connection);
                    break;
            }
        }

        private void LogClose(in NetickConnectionEvent e)
        {
            string why = e.CloseReason switch
            {
                NetickCloseReason.Timeout when ApprovesConnections => "compatibility handshake timed out",
                NetickCloseReason.Undecided => "the game did not decide on the request in time",
                NetickCloseReason.IdentityMismatch => "the remote's identity is not the one its platform reports",
                NetickCloseReason.NoPeerId => "no peer id is free for a member that asked for one",
                NetickCloseReason.NotAdmitted => $"peer {e.Peer} could not be admitted",
                NetickCloseReason.BadPeerId => $"the session host gave peer id {e.Peer}, which this sandbox cannot hold",
                NetickCloseReason.CoreKick => $"peer {e.Peer} was kicked ({e.KickReason})",
                _ => null,
            };
            if (why != null)
                LogWarning($"Connection closed: {why}.");
        }

        internal void PollInbound()
        {
            ConfigureConnections();
            _transport?.Poll();
            WatchRoom();
            ExpireHostWait();
            _conns.Update(_frameTime);
            FlushConnections();
            Rpc.Drain();
        }

        // One walk over the connections with datagrams to send. Transports copy on Send, so the core's view is enough: no per-datagram garbage.
        internal void SendOutbound()
        {
            int cursor = 0;
            while (World.PopSend(ref cursor, out long slot, out var datagram))
                if (_conns.TryGetTransport(slot, out int connectionId))
                    _transport.Send(connectionId, datagram);
        }

        internal long SourceConnection(uint peer)
        {
            long conn   = ConnectionFor(peer);
            int  cursor = 0;
            return conn == NetickWorld.InvalidConnection && _conns.Count == 1 && _conns.NextConnection(ref cursor, out _, out _, out long only) ? only : conn;
        }

        // A client takes its server (the hello's role) as its hub, the one remote it believes about who called an RPC.
        private void Admitted(in NetickConnectionEvent e)
        {
            int    connectionId = e.Connection;
            uint   peerId       = e.Peer;
            string address      = AddressOfLink(connectionId);
            if (address != null)
                (_addresses[connectionId], _peerByAddress[address]) = (address, peerId);
            _membershipDirty = true;
            _session.ClearUnclaimed(peerId);
            if ((e.Flags & NetickHelloFlags.SessionHost) != 0 && StartMode == NetworkStartMode.Peer && !IsSessionHost)
                RememberSessionHost(connectionId);
            if (!IsServer && e.Role != NetickHelloRole.Member)
            {
                _hostConn = e.Conn;
                _hostPeer = peerId;
                RememberSessionHost(connectionId);
            }

            if (!_roomOwnerKnown && Room != null)
                ResolveRoomOwner();

            bool toServer = !IsServer && StartMode == NetworkStartMode.Client && e.Role == NetickHelloRole.Server;
            if (IsServer && peerId != Self)
                _sim.DestroyAdoptedInputsOf(peerId);
            if (toServer || (IsServer && ForwardInput))
                World.SetGroupInterest(e.Conn, InputGroup, true);
            InterestManagement.Joined(peerId);
            Rpc.OnConnect(e.Conn, peerId, hub: e.Role != NetickHelloRole.Member);
            _sim.OnConnected(e.Conn);
            AdmitMember(peerId, e.Identity, (e.Flags & NetickHelloFlags.Spectates) != 0);
            _inSession |= StartMode == NetworkStartMode.Peer;
            LogLifecycle($"Peer {peerId} connected.");
            Events.PeerConnected(NetworkPlayerId.FromNative(peerId));
            _serverDue |= toServer;
        }

        private bool _serverDue;

        /// <summary>Client: admitted, with a complete server tick, told before its objects start.</summary>
        internal void TellConnectedToServer()
        {
            if (!_serverDue || _hostConn == NetickWorld.InvalidConnection || !World.ConnectionTick(_hostConn).IsValid)
                return;
            _serverDue = false;
            if (IsMigratingHost)
                EndHostMigration();
            else
                Events.ConnectedToServer();
        }

        // A peer left; its connection lasts until the next poll, so its objects follow their prefab policy first, on servers and P2P survivors.
        // Only the session host adopts; a client that loses its host waits for MigrateHost.
        private void Departed(in NetickConnectionEvent e)
        {
            int  connectionId = e.Connection;
            uint peer         = e.Peer;
            _requests.Remove(connectionId);
            TellLeft(peer);
            if (!HasWorld)
                return;
            bool                peerLeave = e.ApplyLeave && (IsServer || StartMode == NetworkStartMode.Peer);
            List<NetworkObject> driven    = null;
            if (peerLeave)
            {
                driven = new List<NetworkObject>();
                _sim.CollectDrivenBy(peer, driven);   // before the policy clears their input owner
                World.ApplyPeerLeave(NetworkPlayerId.FromNative(peer), adopt: IsSessionHost);
            }

            bool fromServer = e.Conn == _hostConn && StartMode == NetworkStartMode.Client;
            bool migrates   = fromServer && IsRunning && CanMigrate;
            if (e.Conn == _hostConn)
            {
                _hostConn  = NetickWorld.InvalidConnection;
                _serverDue = false;
                if (IsRunning && StaysAfterSession && !_hostMigration && !CoreConfig.Relay)
                {
                    _resetRequested  = true;
                    _retryAfterReset = e.Reason == NetickDisconnectReason.Lost && ReconnectAttempts > 0 && _given is INetworkDialer &&
                                       RejoinTarget.address != null;
                }
            }

            ForgetAddress(connectionId, peer);
            _membershipDirty = true;
            _session.ForgetMember(peer);
            if (IsRunning)
                LogLifecycle($"Peer {peer} disconnected.");
            Rpc.OnDisconnect(e.Conn);
            InterestManagement.Forget(peer);
            ClearMember(peer);
            if (driven != null)
                for (int i = 0; i < driven.Count; i++)
                    if (driven[i].Alive)
                        driven[i].InvokeInputOwnerLeft();
            Events.PeerDisconnected(NetworkPlayerId.FromNative(peer), (NetworkDisconnectReason)e.Reason);
            if (migrates)
                BeginHostMigration(peer, (NetworkDisconnectReason)e.Reason);
            else if (fromServer)
                Events.DisconnectedFromServer((NetworkDisconnectReason)e.Reason);
        }

        private string AddressOfLink(int connectionId) => _given is ITransportAddresses t ? t.RemoteAddress(connectionId) : null;

        private void ForgetAddress(int connectionId, uint peer)
        {
            if (!_addresses.Remove(connectionId, out string address))
                return;
            if (_peerByAddress.TryGetValue(address, out uint at) && at == peer)
                _peerByAddress.Remove(address);
        }

        private readonly Dictionary<int, string>  _addresses     = new();
        private readonly Dictionary<string, uint> _peerByAddress = new();

        /// <summary>The transport's address for <paramref name="peer"/> (IP and port, a SteamID); null without a direct connection or answer.</summary>
        public string GetAddress(NetworkPlayerId peer)
            => peer.IsValid && _conns.TryGetTransportFor(peer.Native, out int link) && _addresses.TryGetValue(link, out string a) ? a : null;

        /// <summary>The session host's address (<see cref="GetAddress"/>); null on the session host or without that connection.</summary>
        public string ServerAddress => IsRunning && _conns.TryGetTransport(SessionHostLink, out int link) && _addresses.TryGetValue(link, out string a) ? a : null;

        /// <summary>The peer at <paramref name="address"/>, written as <see cref="GetAddress"/> does; Invalid if none.</summary>
        public NetworkPlayerId FindPlayerByAddress(string address)
            => address != null && _peerByAddress.TryGetValue(address, out uint peer) ? NetworkPlayerId.FromNative(peer) : NetworkPlayerId.Invalid;

        // A server or host asks the game about a member before answering it: nothing, not even the hello, goes out before it is let in.
        private bool ApprovesConnections => IsServer;

        private void Ask(int connectionId, ulong identity, bool spectator, ReadOnlySpan<byte> data)
        {
            var request = new NetworkConnectionRequest(this, connectionId, identity, AddressOfLink(connectionId), spectator, data);
            _requests[connectionId] = request;
            Events.ConnectRequest(request);
            if (!request.IsDecided && !request.IsDeferred)
                request.Accept();
        }

        internal void DecideRequest(NetworkConnectionRequest request, bool accept, ReadOnlySpan<byte> reason)
        {
            if (!_requests.TryGetValue(request.Link, out NetworkConnectionRequest asked) || asked != request)
                return;
            _requests.Remove(request.Link);
            ConfigureConnections();
            if (accept)
                _conns.Accept(request.Link);
            else
                _conns.Refuse(request.Link, reason);
            FlushConnections();
        }

        private void SessionArrived(int connectionId, uint peer, uint epoch, ReadOnlySpan<byte> settings)
        {
            if (!IsAwaitingSession)
                return;
            if (!SessionSettings.TryRead(settings, _own, out NetickConfig session, out int[] strides, out byte[] core))
            {
                _conns.Reject(connectionId, NetickCompatibilityResult.InvalidDescriptor);
                return;
            }

            try
            {
                BeginSession(session, strides, core, peer, sessionHost: false, assignedEpoch: epoch);
            }
            catch (Exception e)
            {
                LogException(e);
                _conns.Reject(connectionId, NetickCompatibilityResult.ConfigurationMismatch);
                _resetRequested = true;
                return;
            }

            if (!ConnectSession())
                _resetRequested = true;
            else
                LogLifecycle($"Joined with the server's settings: {TickRate:0} ticks a second, up to {_settings.MaxPlayers} players.");
        }

        private void PollForSession()
        {
            ConfigureConnections();
            _transport?.Poll();
            _conns.Update(_frameTime);
            FlushConnections();
            if (IsAwaitingSession)
            {
                AwaitRoom();
                if (IsAwaitingSession && Room is { } room)
                    RetryRoomDial(room);
            }
        }

        private void ConnectFailed(ConnectionFailedReason reason)
        {
            if (!IsRunning || IsLeaving || _resetRequested)
                return;
            if (Room != null && reason is ConnectionFailedReason.Timeout or ConnectionFailedReason.Refused)
            {
                if (IsMigratingHost)
                {
                    LogLifecycle($"Migration dial to the new host did not complete ({ReasonText(reason)}); retrying.");
                    return;
                }

                if (StartMode == NetworkStartMode.Peer && (IsSessionHost || _inSession))
                {
                    LogLifecycle($"Room mesh dial did not complete ({ReasonText(reason)}); continuing.");
                    return;
                }
            }

            LogWarning($"Could not connect: {ReasonText(reason)}.");
            RetryFailed(reason);   // before the game hears it, so it reads whether another attempt follows
            Events.ConnectFailed(reason);
        }

        private static string ReasonText(ConnectionFailedReason reason) => reason switch
        {
            ConnectionFailedReason.Timeout => "the remote did not answer in time",
            ConnectionFailedReason.Refused => "the remote refused the connection",
            ConnectionFailedReason.ServerFull => "the remote has no room",
            _ => "the remote runs another build",
        };

        private void CompatibilityRejected(NetickCompatibilityResult result)
        {
            LastCompatibilityError = result;
            LogError($"Connection rejected: {NetickWorld.CompatibilityResultText(result)}");
            Events.CompatibilityRejected(result);
        }

        // An ITransportRoom keeps the settings in its room, connects its members, and makes its owner the session host, who writes
        // them if absent. Peers join from them; when the platform names a new room owner, every member migrates to it.

        private const double RoomDialInterval = 0.25;

        private ulong  _roomOwner;       // the room's owner as last seen, by platform id; 0 = none yet
        private uint   _roomOwnerPeer;
        private bool   _roomOwnerKnown;
        private bool   _outOfRoom;       // left the room's session or was put out of it: back only on Reconnect
        private bool   _rejoinRoom;      // Reconnect asked: the next session joins the room's
        private bool   _roomDialStopped; // explicit refusal/incompatibility: stop retrying room dials
        private double _roomDialAt;
        private uint   _migratingFrom;

        private ITransportRoom Room => _given is ITransportRoom { InRoom: true } room ? room : null;

        private static ITransportRoom PeerRoom(SandboxLaunchData d) => d.Mode == NetworkStartMode.Peer && d.Transport is ITransportRoom { InRoom: true } room ? room : null;
        private static bool           OwnsRoom(ITransportRoom room, SandboxLaunchData d)
            => room.RoomOwner != 0 && room.RoomOwner == (d.Transport is ITransportIdentity platform ? platform.LocalIdentity : 0);

        private bool TryRoomSession(SandboxLaunchData d, out NetickConfig session, out int[] strides, out byte[] core)
        {
            (session, strides, core) = (null, null, null);
            if (PeerRoom(d) is not { } room || !room.TryGetSessionSettings(out byte[] settings))
                return false;
            if (SessionSettings.TryRead(settings, _own, out session, out strides, out core))
                return true;
            LogWarning("The room's session settings are not ones this build can read.");
            return false;
        }

        private static bool WaitsForRoom(SandboxLaunchData d) => PeerRoom(d) is { } room && !room.TryGetSessionSettings(out _) && !OwnsRoom(room, d);

        // A peer that owns its room hosts the session it begins.
        private static bool SessionHostOf(SandboxLaunchData d) => PeerRoom(d) is { } room && OwnsRoom(room, d);

        private void JoinRoom()
        {
            ITransportRoom room = Room;
            if (room == null || _outOfRoom)
                return;
            _roomDialStopped = false;
            if (IsAwaitingSession && StartMode == NetworkStartMode.Client)
            {
                _roomOwner  = room.RoomOwner;
                _roomDialAt = _frameTime + RoomDialInterval;
                room.ConnectToRoom(everyone: false);
            }
            else if (!IsAwaitingSession)
                InRoom(room);
        }

        private void InRoom(ITransportRoom room)
        {
            _roomOwner = room.RoomOwner;
            ResolveRoomOwner();
            if (IsSessionHost && _roomOwner == RoomSelf)
                room.SetSessionSettings(SessionSettings.Write(World, _settings, _inputStrides));
            if (StartMode == NetworkStartMode.Peer && !IsSessionHost)
            {
                room.ConnectToRoom(everyone: true);
                _roomDialAt = _frameTime + RoomDialInterval;
            }
        }

        private void AwaitRoom()
        {
            if (_outOfRoom || PeerRoom(_launch) is not { } room || WaitsForRoom(_launch))
                return;
            bool joined = TryRoomSession(_launch, out NetickConfig session, out int[] strides, out byte[] core);
            try
            {
                BeginSession(session, strides, core, 0, OwnsRoom(room, _launch));
            }
            catch (Exception e)
            {
                LogException(e);
                _resetRequested = true;
                return;
            }

            if (!ConnectSession())
            {
                _resetRequested = true;
                return;
            }

            LogLifecycle(joined ? $"Joined with the room's settings: {TickRate:0} ticks a second, up to {_settings.MaxPlayers} players." : "Began the room's session with this peer's settings.");
            InRoom(room);
        }

        private ulong RoomSelf => _given is ITransportIdentity platform ? platform.LocalIdentity : 0;

        private void WatchRoom()
        {
            ITransportRoom room = Room;
            if (room == null || !HasWorld)
                return;
            ulong roomOwner = room.RoomOwner;
            if (roomOwner == 0)
                return;
            if (roomOwner == _roomOwner)
            {
                if (!_roomOwnerKnown)
                    ResolveRoomOwner();
                if (IsMigratingHost && !IsSessionHost && CanMigrate && roomOwner == RoomSelf)
                {
                    LogLifecycle($"The room's owner is now this member: migrating from host peer {_migratingFrom}.");
                    Migrate(NetworkPlayerId.FromNative(_migratingFrom), becomeHost: true);
                    return;
                }

                RetryRoomDial(room);
                return;
            }

            uint lost  = _roomOwnerPeer;
            bool known = _roomOwnerKnown;
            if (!known && !IsMigratingHost && StartMode == NetworkStartMode.Client && _hostConn != NetickWorld.InvalidConnection)
                (lost, known) = (_hostPeer, true);
            _roomOwner = roomOwner;
            ResolveRoomOwner();
            bool me = roomOwner == RoomSelf;
            if ((!known && !IsMigratingHost) || (known && lost == Self) || !CanMigrate)
                return;
            if (!known)
                lost = _migratingFrom;
            LogLifecycle($"The room's owner is now {(me ? "this member" : $"platform id {roomOwner}")}: migrating from host peer {lost}.");
            Migrate(NetworkPlayerId.FromNative(lost), becomeHost: me);
            if (!me)
            {
                _roomDialStopped = false;
                room.ConnectToRoom(everyone: StartMode == NetworkStartMode.Peer);
                _roomDialAt = _frameTime + RoomDialInterval;
            }
        }

        private void RetryRoomDial(ITransportRoom room)
        {
            if (_outOfRoom || _roomDialStopped || IsLeaving || _resetRequested || _frameTime < _roomDialAt)
                return;
            if (IsAwaitingSession && StartMode == NetworkStartMode.Client)
            {
                ulong owner = room.RoomOwner;
                if (_conns.Count == 0 && owner != 0 && owner != RoomSelf)
                {
                    _roomOwner = owner;
                    room.ConnectToRoom(everyone: false);
                    _roomDialAt = _frameTime + RoomDialInterval;
                }

                return;
            }

            if (IsMigratingHost && !IsServer && StartMode == NetworkStartMode.Client && _hostConn == NetickWorld.InvalidConnection)
            {
                room.ConnectToRoom(everyone: false);
                _roomDialAt = _frameTime + RoomDialInterval;
                return;
            }

            if (StartMode == NetworkStartMode.Peer && HasWorld)
            {
                room.ConnectToRoom(everyone: true);
                _roomDialAt = _frameTime + RoomDialInterval;
            }
        }

        private bool CanMigrate => StartMode == NetworkStartMode.Peer || (StartMode == NetworkStartMode.Client && (_hostMigration || CoreConfig.Relay));

        private void ResolveRoomOwner()
        {
            _roomOwnerKnown = false;
            if (_roomOwner == 0)
                return;
            if (_roomOwner == RoomSelf)
            {
                _roomOwnerPeer  = Self;
                _roomOwnerKnown = !_awaitingPeerId;
                return;
            }

            if (_given is ITransportIdentity platform)
            {
                int cursor = 0;
                while (_conns.NextConnection(ref cursor, out int connection, out uint peer, out _))
                    if (platform.TryGetRemoteIdentity(connection, out ulong id) && id == _roomOwner)
                    {
                        _roomOwnerPeer  = peer;
                        _roomOwnerKnown = true;
                        return;
                    }
            }

            ReadOnlySpan<int> table = MembersTable();
            for (uint p = 0; p < (uint)NetickMembers.Rows(table); p++)
            {
                NetickMember row = NetickMembers.Get(table, p);
                if (row.IsPresent && row.Identity == _roomOwner)
                {
                    _roomOwnerPeer  = p;
                    _roomOwnerKnown = true;
                    return;
                }
            }
        }

        // Host migration: the session (NetickSession) runs it and the host's snapshots; the sandbox does the engine's part.
        // Non-RPC messages start with a word no batch does, [0][0][kind][0]: NetickSession.SnapshotPartKind carries snapshots.

        internal const byte UserData     = 2;
        internal const int  SystemHeader = 4;

        private NativeBytes _partOut;

        internal static unsafe void WriteSystemHeader(byte* b, byte kind)
        {
            b[0] = b[1] = b[3] = 0;
            b[2] = kind;
        }

        internal void ReceiveSystemMessage(uint peer, ReadOnlySpan<byte> data)
        {
            if (data[2] == NetickSession.SnapshotPartKind && !IsSessionHost && !_session.ReceiveMigrationSnapshotPart(peer, data))
                LogWarning("A migration snapshot from the host could not be read.");
            else if (data[2] == UserData)
                Events.DataReceived(NetworkPlayerId.FromNative(peer), data.Slice(SystemHeader));
        }

        private void ReleaseTransfers()
        {
            _partOut.Free();
            _session.Free();
        }

        // The game or its lobby names the successor; the sandbox hands it the host's objects and scenes, plus snapshots of what it never received.

        private NetickSession _session = new() { MigrationReconnectSeconds = 10f, MigrationWaitSeconds = 20f };

        /// <summary>Host-client: seconds a new host waits for members to reconnect; later ones count as having left. Non-positive waits for ever.</summary>
        public float MigrationReconnectSeconds
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _session.MigrationReconnectSeconds;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _session.MigrationReconnectSeconds = value;
        }

        /// <summary>Host-client: seconds a client that lost its host waits to reach a new one; then it leaves the session
        /// (<see cref="NetworkCallbacks.OnDisconnectedFromServer"/>). Non-positive waits for ever.</summary>
        public float MigrationWaitSeconds
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _session.MigrationWaitSeconds;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _session.MigrationWaitSeconds = value;
        }

        /// <summary>The host left and no new one has taken over yet, from <see cref="NetworkCallbacks.OnHostMigrationStarted"/>
        /// to <see cref="NetworkCallbacks.OnHostMigrationEnded"/>.</summary>
        public bool IsMigratingHost { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _session.IsMigratingHost; }

        /// <summary>Seconds between a host's snapshots, so a successor recovers what it never received (out of interest, input-owner-only,
        /// state-owner-only); first whole, then deltas. 0 sends none.</summary>
        public float MigrationSnapshotSeconds
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _session.MigrationSnapshotSeconds;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => _session.MigrationSnapshotSeconds = value;
        }

        private bool _warnedStateOwnerOnly;

        internal void CheckStateOwnerOnlySnapshots(NetworkObject obj)
        {
            // A relaying server is not migratable by itself: Host Migration says so (a client also by its own relay config, as CanMigrate).
            bool migratable = StartMode == NetworkStartMode.Peer || _hostMigration ||
                              (StartMode == NetworkStartMode.Client && CoreConfig.Relay);
            if (_warnedStateOwnerOnly || !migratable || MigrationSnapshotSeconds > 0f)
                return;
            _warnedStateOwnerOnly = true;
            LogWarning($"'{obj.name}' has state-owner-only properties, but Migration Snapshot Seconds is 0: a new host will not have their values.", obj);
        }

        /// <summary>A complete snapshot from the host is held for a migration.</summary>
        public bool HasMigrationSnapshot { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _session.HasMigrationSnapshot; }

        /// <summary>On a host: the size in bytes of the last snapshot sent to a member that held the one before it. 0 until one was.</summary>
        public int MigrationSnapshotBytes { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _session.MigrationSnapshotBytes; }

        /// <summary>On a host: the size in bytes of the last snapshot sent whole, as a member's first one is. 0 until one was.</summary>
        public int MigrationSnapshotFullBytes { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _session.MigrationSnapshotFullBytes; }

        /// <summary>The host-client host left. Call on every remaining client once a successor is named, <paramref name="becomeHost"/>
        /// true only on it; it takes over the host's objects and scenes, whatever their prefab's leave policy, and the others connect
        /// to it within <see cref="MigrationReconnectSeconds"/>. A successor that leaves first passes both hosts' objects on. Members
        /// in a room (<see cref="ITransportRoom"/>), which every peer is, migrate by themselves when the room names a new owner.</summary>
        public void MigrateHost(NetworkPlayerId lostHost, bool becomeHost)
        {
            if (!IsRunning)
                return;
            if (!lostHost.IsValid)
                throw new ArgumentException("The departed host must be a peer.", nameof(lostHost));
            if (lostHost == LocalPeer)
                throw new ArgumentException("A member cannot migrate away from itself.", nameof(lostHost));
            if (StartMode == NetworkStartMode.Peer || Room != null)
                throw new InvalidOperationException("A room names this session's host: its members migrate when it names a new owner.");
            Migrate(lostHost, becomeHost);
        }

        // A mesh peer's objects follow their leave policy; a host-client host's all pass to the successor.
        private void Migrate(NetworkPlayerId lostHost, bool becomeHost)
        {
            BeginHostMigration(lostHost.Native, NetworkDisconnectReason.Lost);
            CloseConnectionsTo(lostHost.Native);
            bool moved = StartMode != NetworkStartMode.Peer;
            _sim.CatchUpAfterMigration(lostHost.Native, moved, takingOver: becomeHost);   // what steps back or is recovered is not a change seen
            if (!becomeHost)
            {
                LogLifecycle($"Another member takes over from host peer {lostHost}.");
                _session.FollowNewHost(World, lostHost.Native, moved);
                if (!moved)
                    EndHostMigration();
                return;
            }

            LogLifecycle($"Taking over from host peer {lostHost}.");
            _sim.DetachPrediction();
            // A host-client host's player stays until the new host has set up: then it leaves this server as any player does.
            Tick hostTick = moved && _hostTimelineSeen.IsValid && ConnectionCount == 0 ? World.Tick + _hostTimelineAhead : Tick.Invalid;
            if (_session.TakeOver(World, lostHost.Native, moved, hostTick) > 0)
                LogWarning("The host's last migration snapshot could not be applied.");
            if (moved)
            {
                (IsServer, Mode) = (true, "Host (migrated)");
                if (_conditionsFromEditorDefault && !Network.EditorStartConditionsForServers && _simulated != null)
                {
                    _simulated.Conditions        = new NetworkConditions();
                    _conditionsFromEditorDefault = false;
                }

                EnableServerRelays(includePools: true);
            }
            // An authoritative session's new host holds the others to their input, as the old one did, counting what they have here.
            if (moved && _settings.Authoritative)
            {
                AllowInputs();
                World.SetAcceptRemoteEntities(false);
            }

            _sessionHost = true;
            _sim.DrainEvents();   // after role/session-host flip so OnStateOwnerChanged and recovered NetworkStarts see IsServer / IsSessionHost
            _scenes.BecomeSceneOwner();
            BeginMembership();
            _session.TookOver(World, _members, ref _conns, Self, moved, _frameTime);
        }

        // After the frame's objects are bound: the objects it took over are there to set up, then the old host's player leaves.
        private void TellBecameHost()
        {
            if (!_session.TakeBecameHost())
                return;
            _sim.ApplyTakenOver();   // so what the game changes on them stays
            Events.BecameHost();
            while (_session.NextMovedFrom(out uint peer))
                LeaveWithoutConnection(peer, transferAll: true);
            EndHostMigration();
        }

        private Tick _hostTimelineSeen = Tick.Invalid;
        private int  _hostTimelineAhead;

        /// <summary>Each frame on a host-client client: where the host's timeline is against this world's ticks, kept from the host's newest
        /// tick, so a successor counts on from the host's ticks. A predicting client is on it already, at the tick it predicted.</summary>
        private void FollowHostTimeline()
        {
            Tick newest = HostTick;
            if (!newest.IsValid || newest == _hostTimelineSeen)
                return;
            _hostTimelineSeen  = newest;
            _hostTimelineAhead = (HasPrediction ? _sim.SteppedTick : newest) - World.Tick;
        }

        /// <summary>A member with no connection left this server, as a closed connection leaves: told first, while its objects are still there.</summary>
        private void LeaveWithoutConnection(uint peer, bool transferAll)
        {
            TellLeft(peer);
            if (!HasWorld)
                return;
            var driven = new List<NetworkObject>();
            _sim.CollectDrivenBy(peer, driven);
            World.ApplyPeerLeave(NetworkPlayerId.FromNative(peer), adopt: true, transferAll);
            _sim.DestroyAdoptedInputsOf(peer);
            InterestManagement.Forget(peer);
            ClearMember(peer);
            for (int d = 0; d < driven.Count; d++)
                if (driven[d].Alive)
                    driven[d].InvokeInputOwnerLeft();
        }

        private void BeginHostMigration(uint lostHost, NetworkDisconnectReason reason)
        {
            if (!_session.BeginHostMigration((NetickDisconnectReason)reason, _frameTime, waits: StartMode == NetworkStartMode.Client))
                return;
            _migratingFrom = lostHost;
            LogLifecycle($"Host peer {lostHost} left: waiting for another member to take over.");
            Events.HostMigrationStarted(NetworkPlayerId.FromNative(lostHost));
        }

        private void EndHostMigration()
        {
            if (!_session.EndHostMigration())
                return;
            LogLifecycle("A new host took over.");
            Events.HostMigrationEnded();
        }

        private void ExpireHostWait()
        {
            if (IsServer || !_session.HostWaitExpired(_frameTime))
                return;
            LogLifecycle($"No new host within {MigrationWaitSeconds:0.#} seconds: leaving the session.");
            if (StaysAfterSession)
                (_resetRequested, _retryAfterReset) = (true, false);
            Events.DisconnectedFromServer((NetworkDisconnectReason)_session.HostLostReason);
        }

        private void ExpireAwaitedMembers()
        {
            while (_session.NextUnreturnedMember(World, _members, ref _conns, _frameTime, out uint peer))
            {
                LogLifecycle($"Peer {peer} did not reconnect after the migration; it left with the old host.");
                LeaveWithoutConnection(peer, transferAll: false);
            }
        }

        private void CloseConnectionsTo(uint peer)
        {
            ConfigureConnections();
            _conns.Drop(peer, NetickDisconnectReason.Lost, applyLeave: false);
            FlushConnections();
        }

        private static class SessionSettings
        {
            private const int  MaxLayers = 64;
            private const byte AreasOn   = 1, PerPeerRates = 2, LagCompensation = 4;
            private const int  OwnBytes  = 48;

            internal static byte[] Write(NetickWorld world, NetickConfig session, int[] inputStrides)
            {
                int layers = session.AoICellSizes != null ? Math.Min(session.AoICellSizes.Length, MaxLayers) : 0;
                var own    = new byte[OwnBytes + layers * 12];
                own[0] = (byte)((session.EnableAreaOfInterest ? AreasOn : 0) | (session.PerPeerRates ? PerPeerRates : 0) |
                                (session.EnableLagCompensation ? LagCompensation : 0));
                PutInt(own, 4, session.MaxAdditiveScenes);
                PutInt(own, 8, session.CustomInterestGroupCount);
                PutVector(own, 12, session.AoIWorldSize);
                PutFloat(own, 24, session.FullRateDistance);
                PutInt(own, 28, session.MaxDivisor);
                PutInt(own, 32, layers);
                PutFloat(own, 36, session.MaxRewindTime);
                PutInt(own, 40, session.SnapshotPairsToCover);
                PutFloat(own, 44, session.LagCompensationAlphaPrecision);
                for (int l = 0; l < layers; l++)
                    PutVector(own, OwnBytes + l * 12, session.AoICellSizes[l]);
                int[] strides = inputStrides ?? Array.Empty<int>();
                var   fields  = new NetickSessionFields
                {
                    HostMigration             = session.HostMigration,
                    ForwardInput              = session.ForwardInput,
                    Authoritative             = session.Authoritative,
                    MigrationSnapshotSeconds  = session.MigrationSnapshotSeconds,
                    MigrationReconnectSeconds = session.MigrationReconnectSeconds,
                    MigrationWaitSeconds      = session.MigrationWaitSeconds,
                    SyncDivisor               = session.SyncDivisor,
                };
                var   bytes   = new byte[NetickSessionSettings.Bytes(strides.Length / 2, own.Length)];
                if (!NetickSessionSettings.Write(bytes, world, fields, strides, own))
                    throw new InvalidOperationException("The world could not write its session settings.");
                return bytes;
            }

            // The session's settings on a copy of this member's own.
            internal static bool TryRead(ReadOnlySpan<byte> data, NetickConfig local, out NetickConfig adopted, out int[] inputStrides, out byte[] core)
            {
                (adopted, inputStrides, core) = (null, null, null);
                if (!NetickSessionSettings.TryRead(data, out NetickSessionFields fields, out ReadOnlySpan<byte> coreBytes, out ReadOnlySpan<byte> table, out ReadOnlySpan<byte> own) ||
                    own.Length < OwnBytes)
                    return false;
                byte flags = own[0];
                int additive = GetInt(own, 4), layers = GetInt(own, 32);
                if (additive < 0 || additive > 256 || layers < 0 || layers > MaxLayers || own.Length != OwnBytes + layers * 12)
                    return false;
                int count   = NetickSessionSettings.InputStrideCount(table);
                var strides = new int[count * 2];
                for (int k = 0; k < count; k++)
                {
                    NetickSessionSettings.GetInputStride(table, k, out strides[k * 2], out strides[k * 2 + 1]);
                    if (!EntityTypes.IsInput(strides[k * 2]))
                        return false;
                }

                adopted                               = NetickConfig.CopyOf(local);
                adopted.HostMigration                 = fields.HostMigration;
                adopted.ForwardInput                  = fields.ForwardInput;
                adopted.Authoritative                 = fields.Authoritative;
                adopted.MigrationSnapshotSeconds      = fields.MigrationSnapshotSeconds;
                adopted.MigrationReconnectSeconds     = fields.MigrationReconnectSeconds;
                adopted.MigrationWaitSeconds          = fields.MigrationWaitSeconds;
                adopted.SyncDivisor                   = fields.SyncDivisor;
                adopted.MaxAdditiveScenes             = additive;
                adopted.EnableAreaOfInterest          = (flags & AreasOn) != 0;
                adopted.PerPeerRates                  = (flags & PerPeerRates) != 0;
                adopted.CustomInterestGroupCount      = GetInt(own, 8);
                adopted.AoIWorldSize                  = GetVector(own, 12);
                adopted.FullRateDistance              = GetFloat(own, 24);
                adopted.MaxDivisor                    = GetInt(own, 28);
                adopted.EnableLagCompensation         = (flags & LagCompensation) != 0;
                adopted.MaxRewindTime                 = GetFloat(own, 36);
                adopted.SnapshotPairsToCover          = GetInt(own, 40);
                adopted.LagCompensationAlphaPrecision = GetFloat(own, 44);
                adopted.AoICellSizes                  = new Vector3[layers];
                for (int l = 0; l < layers; l++)
                    adopted.AoICellSizes[l] = GetVector(own, OwnBytes + l * 12);
                inputStrides = strides;
                core         = coreBytes.ToArray();
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void  PutInt(Span<byte> s, int at, int v)     => BinaryPrimitives.WriteInt32LittleEndian(s.Slice(at), v);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int   GetInt(ReadOnlySpan<byte> s, int at)    => BinaryPrimitives.ReadInt32LittleEndian(s.Slice(at));
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void  PutFloat(Span<byte> s, int at, float v) => BinaryPrimitives.WriteInt32LittleEndian(s.Slice(at), BitConverter.SingleToInt32Bits(v));
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static float GetFloat(ReadOnlySpan<byte> s, int at)  => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(s.Slice(at)));

            private static void PutVector(Span<byte> s, int at, Vector3 v)
            {
                PutFloat(s, at, v.x);
                PutFloat(s, at + 4, v.y);
                PutFloat(s, at + 8, v.z);
            }

            private static Vector3 GetVector(ReadOnlySpan<byte> s, int at) => new(GetFloat(s, at), GetFloat(s, at + 4), GetFloat(s, at + 8));
        }
    }
}
