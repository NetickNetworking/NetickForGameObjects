using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

namespace Netick.Unity
{
    /// <summary>A sandbox's RPCs: batching, routing, checking callers, and running them at the start of the tick.
    /// Routing follows the shape of the session: a hub (server or host) reaches every peer directly and relays
    /// what a client sends; a client sends everything to its hub; peers of a mesh send to
    /// each other directly. Whoever first receives an RPC from its caller checks that the caller was allowed to make
    /// it. A relayed entry names its caller, and only a hub is believed.</summary>
    internal sealed class RpcDispatcher
    {
        // Entry: [length varint][flags u8][caller, if relayed][target peer, if targeted][target][rpc u8][arguments].
        // Instance target omits BirthPeer when 0, Generation when 1, BehaviourId when 0; within a batch, SameObj
        // reuses the previous instance RPC's NetId (and BehaviourId when HasBeh is clear), and DeltaIndex encodes
        // LocalIndex relative to the previous entry when shorter. Static target is a fixed 4-byte type key.

        private struct BatchState
        {
            public bool  HasLast;
            public NetId LastId;
            public int   LastBeh;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Reset() => HasLast = false;
        }

        private sealed class Conn
        {
            public long               Slot;
            public uint               Peer;
            public bool               Dirty, Disconnected;
            public readonly RpcWriter Reliable   = new();
            public readonly RpcWriter Unreliable = new();
            public BatchState         ReliableState;
            public BatchState         UnreliableState;
        }

        private const int    Channel       = 0;
        private const int    BatchBytes    = 800;
        private const int    RelayHeadroom = 8;
        private const byte   Relayed       = 1 << 0, Targeted = 1 << 1, Static = 1 << 2;
        private const byte   HasBirth      = 1 << 3, HasGen = 1 << 4, HasBeh = 1 << 5, SameObj = 1 << 6, DeltaIndex = 1 << 7;
        private readonly int _reliableLimit, _unreliableLimit;

        // What generated code passes for an RPC: target (2 bits), who may call it (2), reliable,
        // run on the caller too, has a target peer. Negative: an RPC written by hand, unchecked.
        private const int InfoReliable = 16, InfoLocal = 32, InfoTargeted = 64;
        private static RpcPeers TargetOf(int info) => (RpcPeers)(info & 3);
        private static RpcPeers SourceOf(int info) => (RpcPeers)((info >> 2) & 3);

        internal static readonly Dictionary<uint, (CodeGenRegistry.StaticRpcDispatch Run, Func<byte, int> Info)> StaticRpcs = new();

        private static readonly RpcWriter _discard = new();

        internal static RpcWriter Discard()
        {
            _discard.Reset();
            return _discard;
        }

        private readonly NetworkSandbox         _sandbox;
        private readonly Dictionary<long, Conn> _conn     = new();
        private readonly Dictionary<uint, Conn> _byPeer   = new();
        private readonly RpcWriter              _scratch  = new();
        private readonly RpcWriter              _recorded = new();
        private BatchState                      _recordedState;
        private Conn                            _hub;

        /// <summary>A recording to a file is in progress: keep the RPCs every peer sees, so a replay
        /// can fire them again. That is the ones this peer sends or relays to everyone or to proxies,
        /// the ones it sends to <see cref="NetworkPlayerId.ReplayPlayer"/>, and, on a peer that is not the server, the ones it receives.</summary>
        internal bool               Recording;
        private readonly List<Conn> _targets   = new();
        private readonly List<Conn> _dirty     = new();
        private readonly RpcWriter  _deferred  = new();
        private readonly List<uint> _malformed = new();
        private const int           StackArgs  = 1024;
        private int[]               _largeArgs = Array.Empty<int>();

        private NetworkObject _obj;
        private NetId         _callId;
        private int           _callBehId;
        private uint          _callStaticKey;
        private byte          _callRpcId;
        private bool          _callStatic;
        private int           _info;
        private uint          _targetPeer;
        private bool          _skip;

        public RpcDispatcher(NetworkSandbox sandbox, in NetickConfigData config)
        {
            _sandbox         = sandbox;
            _reliableLimit   = config.ReliableMaxMsgBytes > 0 ? config.ReliableMaxMsgBytes : 4096;
            _unreliableLimit = Math.Min(_reliableLimit, config.MtuBytes - 10);
        }

        public int ReliableLimit => _reliableLimit;

        // Again on each play in the editor without a domain reload: a type replaces itself.
        internal static void AddStatic(uint key, CodeGenRegistry.StaticRpcDispatch run, Func<byte, int> info)
        {
            if (StaticRpcs.TryGetValue(key, out var had) && had.Run.Method.DeclaringType != run.Method.DeclaringType)
            {
                NetickLogger.LogError($"[Netick] {run.Method.DeclaringType?.FullName} has the static RPC key of {had.Run.Method.DeclaringType?.FullName}; rename one of them.");
                return;
            }

            StaticRpcs[key] = (run, info);
        }

        /// <param name="hub">The remote is this client's server: it relays, and is believed.</param>
        public void OnConnect(long slot, uint peer, bool hub)
        {
            var c = new Conn { Slot = slot, Peer = peer };
            _conn[slot] = _byPeer[peer] = c;
            if (hub && !_sandbox.IsServer)
                _hub = c;
        }

        public void OnDisconnect(long slot)
        {
            if (!_conn.Remove(slot, out Conn c))
                return;
            c.Disconnected = true;
            if (_byPeer.TryGetValue(c.Peer, out Conn mapped) && mapped == c)
                _byPeer.Remove(c.Peer);
            if (c == _hub)
                _hub = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkDirty(Conn c)
        {
            if (!c.Dirty)
            {
                c.Dirty = true;
                _dirty.Add(c);
            }
        }

        // A caller is allowed where the same peers as a target would be invited; a spectator only where everyone is.
        private bool Allowed(RpcPeers rule, NetworkObject obj, uint peer)
            => rule == RpcPeers.Everyone || (IsTarget(obj, (int)rule, 0, peer, invited: true) && !_sandbox.IsSpectating(NetworkPlayerId.FromNative(peer)));

        private static bool IsTarget(NetworkObject obj, int info, uint targetPeer, uint peer, bool invited)
        {
            if ((info & InfoTargeted) != 0)
                return targetPeer == peer;
            switch (TargetOf(info))
            {
                case RpcPeers.StateOwner:
                    return obj.StateOwner == peer;
                case RpcPeers.InputOwner:
                    return obj.InputOwner == (int)peer;
                case RpcPeers.Proxies:
                    return invited && obj.StateOwner != peer && obj.InputOwner != (int)peer;
                default:
                    return invited;
            }
        }

        public RpcWriter Begin(NetworkObject obj, int behaviourId, byte rpcId, int info, uint targetPeer)
        {
            var w = Start(obj, info, targetPeer, isStatic: false, skip: obj == null || !obj.Alive || obj.Retiring || !obj.IsValid);
            if (_skip)
                return w;
            if (obj.IsPredictedSpawn)
                throw new InvalidOperationException("RPCs cannot be sent from a predicted spawn before its authoritative identity is confirmed.");
            _callId    = obj.NetId;
            _callBehId = behaviourId;
            _callRpcId = rpcId;
            return w;
        }

        public RpcWriter BeginStatic(uint typeKey, byte rpcId, int info, uint targetPeer)
        {
            var w = Start(null, info, targetPeer, isStatic: true, skip: !_sandbox.IsRunning);
            if (_skip)
                return w;
            _callStaticKey = typeKey;
            _callRpcId     = rpcId;
            return w;
        }

        // Prepare _scratch for argument serialization, unless skipped. A resimulated tick already sent its RPCs the first time.
        private RpcWriter Start(NetworkObject obj, int info, uint targetPeer, bool isStatic, bool skip)
        {
            _obj        = obj;
            _info       = info;
            _targetPeer = targetPeer;
            _callStatic = isStatic;
            _skip       = skip || _sandbox.IsResimulating;
            _scratch.Reset();
            return _scratch;
        }

        public void End(RpcPeers target, bool reliable)
        {
            _info = (int)target | ((int)RpcPeers.Everyone << 2) | (reliable ? InfoReliable : 0);
            End();
        }

        public bool End(ref RpcContext context)
        {
            if (!End())
                return false;
            context = new RpcContext(NetworkPlayerId.FromNative(_sandbox.Self));
            return true;
        }

        public bool End()
        {
            NetworkObject obj        = _obj;
            int           info       = _info;
            uint          self       = _sandbox.Self;
            bool          isStatic   = _callStatic;
            NetId         id         = _callId;
            int           behId      = _callBehId;
            uint          staticKey  = _callStaticKey;
            byte          rpcId      = _callRpcId;
            uint          targetPeer = _targetPeer;
            _obj = null;
            if (_skip || !Allowed(SourceOf(info), obj, self))
            {
                _scratch.Reset();   // not this peer's to call: shared code calls it everywhere, its callers send it
                return false;
            }

            bool               reliable = (info & InfoReliable) != 0;
            bool               targeted = info >= 0 && (info & InfoTargeted) != 0;
            ReadOnlySpan<byte> args     = _scratch.Span;
            int                limit    = (reliable ? _reliableLimit : _unreliableLimit) - RelayHeadroom;
            BatchState         none     = default;
            int                worstLen = EntryBytes(in none, relayed: false, 0, targeted, targetPeer, isStatic, id, behId, args.Length);
            if (worstLen > limit)
                throw new ArgumentException($"RPC exceeds the configured message limit ({limit} bytes).");

            _targets.Clear();
            bool forReplay = targeted && targetPeer == ReplayPeer;
            if (_hub != null)
            {
                if (!forReplay && ForSomeoneElse(obj, info, targetPeer, self))
                    _targets.Add(_hub);
            }
            else
                ResolveTargets(obj, info, targetPeer, except: self);

            int maxBatch = Math.Min(BatchBytes, limit);
            for (int i = 0; i < _targets.Count; i++)
            {
                Conn           c     = _targets[i];
                RpcWriter      dst   = reliable ? c.Reliable : c.Unreliable;
                ref BatchState state = ref (reliable ? ref c.ReliableState : ref c.UnreliableState);
                int            need  = EntryBytes(in state, relayed: false, 0, targeted, targetPeer, isStatic, id, behId, args.Length);
                if (dst.Count > 0 && dst.Count + need > maxBatch && !FlushConn(c, reliable))
                    throw new InvalidOperationException("Reliable RPC queue is full; defer this RPC and retry after progress.");
            }
            // Accept this entry only after every destination has room; flushed older batches stay accepted.
            for (int i = 0; i < _targets.Count; i++)
            {
                Conn           c     = _targets[i];
                RpcWriter      dst   = reliable ? c.Reliable : c.Unreliable;
                ref BatchState state = ref (reliable ? ref c.ReliableState : ref c.UnreliableState);
                WriteEntry(dst, ref state, relayed: false, 0, targeted, targetPeer, isStatic, staticKey, id, behId, rpcId, args);
                MarkDirty(c);
            }

            if (Recording && (forReplay || SeenByAll(info)))
                Record(self, targeted, targetPeer, isStatic, staticKey, id, behId, rpcId, args);
            return IsTarget(obj, info, targetPeer, self, invited: (info & InfoLocal) != 0);
        }

        private static readonly uint ReplayPeer = NetworkPlayerId.ReplayPlayer.Native;

        private static bool SeenByAll(int info)
            => (info & InfoTargeted) == 0 && (TargetOf(info) == RpcPeers.Everyone || TargetOf(info) == RpcPeers.Proxies);

        private static bool ForSomeoneElse(NetworkObject obj, int info, uint targetPeer, uint self)
            => !IsTarget(obj, info, targetPeer, self, invited: false) && ((info & InfoTargeted) != 0 || TargetOf(info) != RpcPeers.InputOwner || obj.InputOwner >= 0);

        private void ResolveTargets(NetworkObject obj, int info, uint targetPeer, uint except)
        {
            _targets.Clear();
            Conn only = null;
            if ((info & InfoTargeted) != 0)
                only = ConnOf(targetPeer, except);
            else if (TargetOf(info) == RpcPeers.StateOwner)
                only = ConnOf(obj.StateOwner.Native, except);
            else if (TargetOf(info) == RpcPeers.InputOwner)
                only = obj.InputOwner.IsValid ? ConnOf(obj.InputOwner.Native, except) : null;
            else
            {
                if (TargetOf(info) == RpcPeers.Proxies)
                {
                    NetworkPlayerId stateOwner = obj.StateOwner;
                    NetworkPlayerId inputOwner = obj.InputOwner;
                    foreach (var kv in _conn)
                    {
                        uint p = kv.Value.Peer;
                        if (p != except && stateOwner != p && inputOwner != (int)p)
                            _targets.Add(kv.Value);
                    }
                }
                else
                    foreach (var kv in _conn)
                        if (kv.Value.Peer != except)
                            _targets.Add(kv.Value);
                return;
            }

            if (only != null)
                _targets.Add(only);
        }

        private Conn ConnOf(uint peer, uint except) => peer != except && _byPeer.TryGetValue(peer, out Conn c) ? c : null;

        private void Relay(bool isStatic, uint staticKey, NetId id, int behId, byte rpcId, ReadOnlySpan<byte> args, NetworkObject obj, int info, uint caller, uint targetPeer, bool reliable)
        {
            ResolveTargets(obj, info, targetPeer, except: caller);
            bool record = Recording && SeenByAll(info);
            if (_targets.Count == 0 && !record)
                return;
            bool targeted = (info & InfoTargeted) != 0;
            int  limit    = reliable ? _reliableLimit : _unreliableLimit;
            int  maxBatch = Math.Min(BatchBytes, limit);
            for (int i = 0; i < _targets.Count; i++)
            {
                Conn           c     = _targets[i];
                RpcWriter      dst   = reliable ? c.Reliable : c.Unreliable;
                ref BatchState state = ref (reliable ? ref c.ReliableState : ref c.UnreliableState);
                int            need  = EntryBytes(in state, relayed: true, caller, targeted, targetPeer, isStatic, id, behId, args.Length);
                if (dst.Count > 0 && dst.Count + need > maxBatch)
                {
                    FlushConn(c, reliable);
                    need = EntryBytes(in state, relayed: true, caller, targeted, targetPeer, isStatic, id, behId, args.Length);
                }

                if (dst.Count + need <= limit)
                {
                    WriteEntry(dst, ref state, relayed: true, caller, targeted, targetPeer, isStatic, staticKey, id, behId, rpcId, args);
                    MarkDirty(c);
                }
            }

            if (record)
                Record(caller, targeted, targetPeer, isStatic, staticKey, id, behId, rpcId, args);
        }

        private void Record(uint caller, bool targeted, uint targetPeer, bool isStatic, uint staticKey, NetId id, int behId, byte rpcId, ReadOnlySpan<byte> args)
        {
            BatchState none   = default;
            int        framed = EntryBytes(in none, relayed: true, caller, targeted, targetPeer, isStatic, id, behId, args.Length);
            if (framed > _reliableLimit)
                return;
            int need = EntryBytes(in _recordedState, relayed: true, caller, targeted, targetPeer, isStatic, id, behId, args.Length);
            if (_recorded.Count > 0 && _recorded.Count + need > _reliableLimit)
                FlushRecorded();
            WriteEntry(_recorded, ref _recordedState, relayed: true, caller, targeted, targetPeer, isStatic, staticKey, id, behId, rpcId, args);
        }

        private void FlushRecorded()
        {
            if (_recorded.Count == 0)
                return;
            _sandbox.World.SendReliable(NetickMessagePeers.Replay, default, _recorded.Span);
            _recorded.Reset();
            _recordedState.Reset();
        }

        private bool FlushConn(Conn c, bool reliable)
        {
            var w = reliable ? c.Reliable : c.Unreliable;
            if (w.Count == 0)
                return true;
            var result = _sandbox.World.SendMessage(c.Slot, c.Peer, reliable ? NetickDelivery.Reliable : NetickDelivery.Unreliable, w.Span, Channel);
            if (reliable && result == NetickSendResult.WouldBlock)
                return false;
            // Queued or undeliverable, the batch is done: one that stayed would fail again every tick.
            w.Reset();
            if (reliable)
                c.ReliableState.Reset();
            else
                c.UnreliableState.Reset();
            bool closing = result == NetickSendResult.ConnectionClosing || result == NetickSendResult.InvalidConnection;
            if (reliable && result != NetickSendResult.Queued && !closing)
                throw new InvalidOperationException($"Reliable RPC enqueue failed: {result}");
            return true;
        }

        public void Flush()
        {
            int count = _dirty.Count;
            if (count > 0)
            {
                int keep = 0;
                for (int i = 0; i < count; i++)
                {
                    Conn c = _dirty[i];
                    if (c.Disconnected)
                    {
                        c.Dirty = false;
                        continue;
                    }

                    bool relOk = FlushConn(c, true);
                    FlushConn(c, false);
                    if (!relOk)
                        _dirty[keep++] = c;
                    else
                        c.Dirty = false;
                }

                if (keep < count)
                    _dirty.RemoveRange(keep, count - keep);
            }

            if (Recording)
                FlushRecorded();
            else
            {
                _recorded.Reset();
                _recordedState.Reset();
            }
        }

        // One walk over the connections with messages waiting; a link that dispatch closes is skipped. A predicting
        // client holds its RPCs for DrainDeferred after the rollback, so they run on the server's state.
        public void Drain()
        {
            bool hold   = _sandbox.Sim.HasPrediction;
            int  cursor = 0;
            while (_sandbox.World.PollMessage(ref cursor, out long slot, out var data, out uint from, out bool reliable))
            {
                if (!_conn.TryGetValue(slot, out Conn c))
                    continue;
                if (data.Length >= NetworkSandbox.SystemHeader && data[0] == 0 && data[1] == 0)
                    _sandbox.ReceiveSystemMessage(c.Peer, data);   // never a valid batch: a zero entry length
                else
                    // Believed only when the hub itself sent it: a server forwards a client's message as that client's.
                    DispatchBatch(data, from, byHub: c == _hub && c.Peer == from, reliable, recorded: false, hold);
            }

            KickMalformed();
        }

        // A server kicks a client whose RPC does not parse, once the messages are read: a build that does
        // not match, or one that writes its own bytes. An RPC it may not call is only ignored.
        private void NoteMalformed(uint from, bool byHub, bool recorded)
        {
            if (byHub || recorded || !_sandbox.IsServer || from == _sandbox.Self)
                _sandbox.LogWarning($"An RPC from peer {NetworkPlayerId.FromNative(from)} does not parse.");
            else if (!_malformed.Contains(from))
                _malformed.Add(from);
        }

        private void KickMalformed()
        {
            if (_malformed.Count == 0)
                return;
            uint[] peers = _malformed.ToArray();
            _malformed.Clear();
            for (int i = 0; i < peers.Length; i++)
            {
                var peer = NetworkPlayerId.FromNative(peers[i]);
                _sandbox.LogWarning($"Peer {peer} sent an RPC that does not parse, so it was kicked.");
                if (_sandbox.IsSessionHost)
                    _sandbox.Kick(peer);
            }
        }

        public void DispatchRecorded(ReadOnlySpan<byte> data)
        {
            if (data.Length >= NetworkSandbox.SystemHeader && data[0] == 0 && data[1] == 0)
                return;
            DispatchBatch(data, _sandbox.Self, byHub: true, reliable: true, recorded: true, hold: false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int VarUIntBytes(uint v)
            => v < (1u << 7) ? 1 : v < (1u << 14) ? 2 : v < (1u << 21) ? 3 : v < (1u << 28) ? 4 : 5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ZigZag(int v) => unchecked((uint)((v << 1) ^ (v >> 31)));

        private static int MeasurePayload(
            in BatchState state,
            bool          relayed,
            uint          caller,
            bool          targeted,
            uint          targetPeer,
            bool          isStatic,
            NetId         id,
            int           behId,
            int           argsLen,
            out byte      flags,
            out uint      deltaZz)
        {
            flags   = (byte)((relayed ? Relayed : 0) | (targeted ? Targeted : 0) | (isStatic ? Static : 0));
            deltaZz = 0;
            int len = 1;
            if (relayed)
                len += VarUIntBytes(caller);
            if (targeted)
                len += VarUIntBytes(targetPeer);
            if (isStatic)
                return len + 4 + 1 + argsLen;

            if (state.HasLast && id.Equals(state.LastId))
            {
                flags |= SameObj;
                if (behId != state.LastBeh)
                {
                    flags |= HasBeh;
                    len   += VarUIntBytes((uint)behId);
                }
            }
            else
            {
                if (id.BirthPeer != 0)
                {
                    flags |= HasBirth;
                    len   += VarUIntBytes(id.BirthPeer);
                }

                int rawBytes = VarUIntBytes(id.LocalIndex);
                if (state.HasLast && rawBytes > 1)
                {
                    uint zz = ZigZag(unchecked((int)(id.LocalIndex - state.LastId.LocalIndex)));
                    if (VarUIntBytes(zz) < rawBytes)
                    {
                        flags   |= DeltaIndex;
                        deltaZz = zz;
                        len     += VarUIntBytes(zz);
                    }
                    else
                        len += rawBytes;
                }
                else
                    len += rawBytes;

                if (id.Generation != 1)
                {
                    flags |= HasGen;
                    len   += VarUIntBytes(id.Generation);
                }

                if (behId != 0)
                {
                    flags |= HasBeh;
                    len   += VarUIntBytes((uint)behId);
                }
            }

            return len + 1 + argsLen;
        }

        private static int EntryBytes(in BatchState state, bool relayed, uint caller, bool targeted, uint targetPeer, bool isStatic, NetId id, int behId, int argsLen)
        {
            int payload = MeasurePayload(in state, relayed, caller, targeted, targetPeer, isStatic, id, behId, argsLen, out _, out _);
            return VarUIntBytes((uint)payload) + payload;
        }

        private static void WriteEntry(
            RpcWriter          dst,
            ref BatchState     state,
            bool               relayed,
            uint               caller,
            bool               targeted,
            uint               targetPeer,
            bool               isStatic,
            uint               staticKey,
            NetId              id,
            int                behId,
            byte               rpcId,
            ReadOnlySpan<byte> args)
        {
            int payload = MeasurePayload(in state, relayed, caller, targeted, targetPeer, isStatic, id, behId, args.Length, out byte flags, out uint deltaZz);
            dst.WriteUInt((uint)payload);
            dst.WriteByte(flags);
            if (relayed)
                dst.WriteUInt(caller);
            if (targeted)
                dst.WriteUInt(targetPeer);
            if (isStatic)
            {
                dst.WriteFixedUInt32(staticKey);
                dst.WriteByte(rpcId);
            }
            else
            {
                if ((flags & SameObj) != 0)
                {
                    if ((flags & HasBeh) != 0)
                        dst.WriteUInt((uint)behId);
                }
                else
                {
                    if ((flags & HasBirth) != 0)
                        dst.WriteUInt(id.BirthPeer);
                    dst.WriteUInt((flags & DeltaIndex) != 0 ? deltaZz : id.LocalIndex);
                    if ((flags & HasGen) != 0)
                        dst.WriteUInt(id.Generation);
                    if ((flags & HasBeh) != 0)
                        dst.WriteUInt((uint)behId);
                }

                dst.WriteByte(rpcId);
                state.HasLast = true;
                state.LastId  = id;
                state.LastBeh = behId;
            }

            if (!args.IsEmpty)
                dst.Append(args);
        }

        private unsafe void DispatchBatch(ReadOnlySpan<byte> data, uint from, bool byHub, bool reliable, bool recorded, bool hold)
        {
            if (data.Length == 1 && data[0] == 0 && byHub)
                return;
            BatchState state = default;
            fixed (byte* p = data)
            {
                var r = new RpcReader(p, data.Length);
                while (r.Remaining > 0)
                {
                    uint len;
                    try
                    {
                        len = r.ReadUInt();
                    }
                    catch (MalformedRpcException)
                    {
                        NoteMalformed(from, byHub, recorded);
                        break;
                    }

                    if (len < 2 || len > (uint)r.Remaining)
                    {
                        NoteMalformed(from, byHub, recorded);
                        break;
                    }

                    ReadOnlySpan<byte> entry = r.ReadBytes((int)len);
                    if (!DecodeHeader(entry, from, ref state, out byte flags, out uint caller, out uint targetPeer, out NetId id, out int behId, out uint staticKey, out byte rpcId, out int args))
                    {
                        NoteMalformed(from, byHub, recorded);
                        break;
                    }

                    if (hold)
                        Defer(flags, caller, targetPeer, id, behId, staticKey, rpcId, entry.Slice(args), from, byHub, reliable, recorded);
                    else if (!DispatchDecoded(flags, caller, targetPeer, id, behId, staticKey, rpcId, entry.Slice(args), from, byHub, reliable, recorded, defer: true) && !byHub && !recorded)
                        break;
                }
            }
        }

        /// <summary>Run the entries whose object was not bound when their batch arrived: an RPC sent
        /// right after a spawn lands in the same frame as the birth. Call after the frame's spawn events.</summary>
        public unsafe void DrainDeferred()
        {
            fixed (byte* p = _deferred.Span)
            {
                var        r     = new RpcReader(p, _deferred.Count);
                BatchState state = default;
                while (r.Remaining > 0)
                {
                    uint               len   = r.ReadUInt();
                    uint               from  = r.ReadUInt();
                    byte               dflag = r.ReadByte();
                    ReadOnlySpan<byte> entry = r.ReadBytes((int)len);
                    state.Reset();
                    if (DecodeHeader(entry, from, ref state, out byte flags, out uint caller, out uint targetPeer, out NetId id, out int behId, out uint staticKey, out byte rpcId, out int args))
                        DispatchDecoded(flags, caller, targetPeer, id, behId, staticKey, rpcId, entry.Slice(args), from, (dflag & 1) != 0, (dflag & 2) != 0, (dflag & 4) != 0, defer: false);
                }
            }

            _deferred.Reset();
            KickMalformed();
        }

        private static unsafe bool DecodeHeader(
            ReadOnlySpan<byte> entry,
            uint               from,
            ref BatchState     state,
            out byte           flags,
            out uint           caller,
            out uint           targetPeer,
            out NetId          id,
            out int            behId,
            out uint           staticKey,
            out byte           rpcId,
            out int            args)
        {
            flags      = 0;
            caller     = from;
            targetPeer = 0;
            id         = default;
            behId      = 0;
            staticKey  = 0;
            rpcId      = 0;
            args       = 0;
            fixed (byte* e = entry)
                try
                {
                    var er = new RpcReader(e, entry.Length);
                    flags = er.ReadByte();
                    if ((flags & Relayed) != 0)
                        caller = er.ReadUInt();
                    if ((flags & Targeted) != 0)
                        targetPeer = er.ReadUInt();
                    if ((flags & Static) != 0)
                    {
                        staticKey = er.ReadFixedUInt32();
                        rpcId     = er.ReadByte();
                    }
                    else
                    {
                        if ((flags & SameObj) != 0)
                        {
                            if (!state.HasLast || (flags & (HasBirth | HasGen | DeltaIndex)) != 0)
                                return false;
                            id    = state.LastId;
                            behId = (flags & HasBeh) != 0 ? (int)er.ReadUInt() : state.LastBeh;
                        }
                        else
                        {
                            uint birth = (flags & HasBirth) != 0 ? er.ReadUInt() : 0;
                            uint localIdx;
                            if ((flags & DeltaIndex) != 0)
                            {
                                if (!state.HasLast)
                                    return false;
                                localIdx = unchecked((uint)((int)state.LastId.LocalIndex + er.ReadWord()));
                            }
                            else
                                localIdx = er.ReadUInt();

                            uint gen = (flags & HasGen) != 0 ? er.ReadUInt() : 1;
                            id    = new NetId { BirthPeer = birth, LocalIndex = localIdx, Generation = gen };
                            behId = (flags & HasBeh) != 0 ? (int)er.ReadUInt() : 0;
                        }

                        rpcId         = er.ReadByte();
                        state.HasLast = true;
                        state.LastId  = id;
                        state.LastBeh = behId;
                    }

                    args = er.Position;
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
        }

        // False for an entry that does not parse; the bytes come from a remote peer.
        private bool DispatchDecoded(
            byte               flags,
            uint               caller,
            uint               targetPeer,
            NetId              id,
            int                behId,
            uint               staticKey,
            byte               rpcId,
            ReadOnlySpan<byte> args,
            uint               from,
            bool               byHub,
            bool               reliable,
            bool               recorded,
            bool               defer)
        {
            if ((flags & Relayed) != 0 && !byHub)
            {
                NoteMalformed(from, byHub, recorded);   // only a hub speaks for another peer
                return true;
            }

            NetworkObject                     no       = null;
            NetworkBehaviour                  b        = null;
            CodeGenRegistry.StaticRpcDispatch run      = null;
            bool                              isStatic = (flags & Static) != 0;
            int                               info;
            if (isStatic)
            {
                if (!StaticRpcs.TryGetValue(staticKey, out var s) || (info = s.Info(rpcId)) < 0)
                {
                    NoteMalformed(from, byHub, recorded);
                    return false;
                }

                run = s.Run;
            }
            else
            {
                var entity = _sandbox.World.Find(id);
                if (!_sandbox.World.IsValidEntity(entity))
                    return true;
                // Not bound yet, or the index still holds an older object whose DESPAWNED event is queued.
                if (!_sandbox.Sim.FindObject(entity.Index, out no) || no.Entity.Generation != entity.Generation)
                {
                    if (defer)
                        Defer(flags, caller, targetPeer, id, behId, staticKey, rpcId, args, from, byHub, reliable, recorded);   // its SPAWNED event is still queued behind this message
                    return true;
                }

                if (!no.Alive || no.Retiring)
                    return true;
                if ((uint)behId >= (uint)no.NetworkedBehaviours.Length)
                {
                    NoteMalformed(from, byHub, recorded);   // every peer's object has the same behaviours
                    return false;
                }

                b    = no.NetworkedBehaviours[behId];
                info = b.RpcInfo(rpcId);
            }

            uint self = _sandbox.Self;
            if (info >= 0 && !byHub)
            {
                // First hand: the caller itself sent this. Is it one it may call, shaped as declared?
                if (!Allowed(SourceOf(info), no, caller) || ((info & InfoTargeted) != 0) != ((flags & Targeted) != 0))
                    return true;
                if (_sandbox.IsServer)
                {
                    Relay(isStatic, staticKey, id, behId, rpcId, args, no, info, caller, targetPeer, reliable);
                    if (!IsTarget(no, info, targetPeer, self, invited: true))
                        return true;
                }
            }

            if (Recording && !recorded && !_sandbox.IsServer)
                Record(caller, (flags & Targeted) != 0, targetPeer, isStatic, staticKey, id, behId, rpcId, args);
            if (Run(b, run, rpcId, caller, args))
                return true;
            NoteMalformed(from, byHub, recorded);
            return false;
        }

        // The arguments are read from a word-aligned copy, so an array among them is read in place on any CPU.
        // A throw from the handler must not abort the drain. False when the arguments do not parse.
        private unsafe bool Run(NetworkBehaviour b, CodeGenRegistry.StaticRpcDispatch run, byte rpcId, uint caller, ReadOnlySpan<byte> args)
        {
            Span<int> words = args.Length <= StackArgs ? stackalloc int[(args.Length + 3) >> 2] : LargeArgs(args.Length);
            fixed (int* w = words)
            {
                args.CopyTo(new Span<byte>(w, args.Length));
                var reader = new RpcReader((byte*)w, args.Length, new RpcContext(NetworkPlayerId.FromNative(caller)));
                try
                {
                    if (b != null)
                        b.DispatchRpc(rpcId, ref reader);
                    else
                        run(_sandbox, rpcId, ref reader);
                }
                catch (MalformedRpcException)
                {
                    return false;
                }
                catch (Exception e)
                {
                    _sandbox.LogException(e, b);
                }
                finally
                {
                    RpcExecution.Executing = false;
                }
            }

            return true;
        }

        private Span<int> LargeArgs(int bytes)
        {
            int words = (bytes + 3) >> 2;
            if (_largeArgs.Length < words)
                _largeArgs = new int[words];
            return new Span<int>(_largeArgs, 0, words);
        }

        // Kept standalone (no cross-entry batch references): length, sender, defer flags, entry.
        private void Defer(byte flags, uint caller, uint targetPeer, NetId id, int behId, uint staticKey, byte rpcId, ReadOnlySpan<byte> args, uint from, bool byHub, bool reliable, bool recorded)
        {
            bool       relayed  = (flags & Relayed) != 0;
            bool       targeted = (flags & Targeted) != 0;
            bool       isStatic = (flags & Static) != 0;
            BatchState none     = default;
            int        payload  = MeasurePayload(in none, relayed, caller, targeted, targetPeer, isStatic, id, behId, args.Length, out byte standaloneFlags, out _);
            _deferred.WriteUInt((uint)payload);
            _deferred.WriteUInt(from);
            _deferred.WriteByte((byte)((byHub ? 1 : 0) | (reliable ? 2 : 0) | (recorded ? 4 : 0)));
            _deferred.WriteByte(standaloneFlags);
            if (relayed)
                _deferred.WriteUInt(caller);
            if (targeted)
                _deferred.WriteUInt(targetPeer);
            if (isStatic)
            {
                _deferred.WriteFixedUInt32(staticKey);
                _deferred.WriteByte(rpcId);
            }
            else
            {
                if ((standaloneFlags & HasBirth) != 0)
                    _deferred.WriteUInt(id.BirthPeer);
                _deferred.WriteUInt(id.LocalIndex);
                if ((standaloneFlags & HasGen) != 0)
                    _deferred.WriteUInt(id.Generation);
                if ((standaloneFlags & HasBeh) != 0)
                    _deferred.WriteUInt((uint)behId);
                _deferred.WriteByte(rpcId);
            }

            if (!args.IsEmpty)
                _deferred.Append(args);
        }
    }

    // Allocation-free RPC argument serialization. Integers are varints, bools bytes, blittable values packed
    // unaligned, and ReadOnlySpan arrays aligned up to a word from where arguments begin so the receiver reads
    // arrays in place from its aligned copy.

    /// <summary>Reusable append-only byte buffer for RPC entries.</summary>
    public sealed class RpcWriter
    {
        private byte[] _data;
        public int Count { get; private set; }

        public RpcWriter(int capacity = 256)
        {
            _data = new byte[Math.Max(16, capacity)];
        }

        public ReadOnlySpan<byte> Span => new ReadOnlySpan<byte>(_data, 0, Count);

        internal int Args;

        public void Reset() => Count = Args = 0;

        private void Ensure(int extraBytes)
        {
            long required = (long)Count + extraBytes;
            if (required <= _data.Length)
                return;
            if (required > int.MaxValue)
                throw new InvalidOperationException("RPC buffer size overflow.");
            int cap = Math.Max(16, _data.Length);
            while (cap < required)
                cap = cap > int.MaxValue / 2 ? (int)required : cap * 2;
            Array.Resize(ref _data, cap);
        }

        public void WriteWord(int value) => WriteUInt(unchecked((uint)((value << 1) ^ (value >> 31))));

        public void WriteUInt(uint value)
        {
            Ensure(5);
            while (value >= 0x80)
            {
                _data[Count++] = (byte)(value | 0x80);
                value          >>= 7;
            }

            _data[Count++] = (byte)value;
        }

        public void WriteByte(byte value)
        {
            Ensure(1);
            _data[Count++] = value;
        }

        public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

        public void WriteUInt16(ushort value)
        {
            Ensure(2);
            _data[Count++] = (byte)value;
            _data[Count++] = (byte)(value >> 8);
        }

        internal void WriteFixedUInt32(uint value)
        {
            Ensure(4);
            _data[Count++] = (byte)value;
            _data[Count++] = (byte)(value >> 8);
            _data[Count++] = (byte)(value >> 16);
            _data[Count++] = (byte)(value >> 24);
        }

        private void Align(int size)
        {
            int mask = RpcReader.AlignMask(size);
            Ensure(mask);
            while (((Count - Args) & mask) != 0)
                _data[Count++] = 0;
        }

        /// <summary>Packed unaligned so mixed-size arguments carry no padding bytes on the wire.</summary>
        public unsafe void WriteBlittable<T>(in T value) where T : unmanaged
        {
            Ensure(sizeof(T));
            fixed (T* src = &value)
            fixed (byte* to = &_data[Count])
                MemoryAllocation.Copy(to, src, sizeof(T));
            Count += sizeof(T);
        }

        /// <summary>A NetworkObject parameter travels as a compact identity. Throws unless it is spawned.</summary>
        public void WriteObject(NetworkObject obj) => WriteNetId(new NetworkObjectRef(obj).Id, hasBeh: false, behId: 0);

        /// <summary>A behaviour parameter travels as a compact identity. Throws unless its object is spawned.</summary>
        public void WriteBehaviour(NetworkBehaviour behaviour)
        {
            var r = new NetworkBehaviourRef<NetworkBehaviour>(behaviour);
            WriteNetId(r.Id, hasBeh: true, behId: r.Behaviour);
        }

        private void WriteNetId(NetId id, bool hasBeh, int behId)
        {
            if (id.LocalIndex == 0)
            {
                WriteByte(0);
                return;
            }

            byte flags = 1;
            if (id.BirthPeer != 0)
                flags |= 2;
            if (id.Generation != 1)
                flags |= 4;
            if (hasBeh && behId != 0)
                flags |= 8;
            WriteByte(flags);
            if (id.BirthPeer != 0)
                WriteUInt(id.BirthPeer);
            WriteUInt(id.LocalIndex);
            if (id.Generation != 1)
                WriteUInt(id.Generation);
            if (hasBeh && behId != 0)
                WriteUInt((uint)behId);
        }

        public unsafe void WriteArray<T>(ReadOnlySpan<T> items) where T : unmanaged
        {
            WriteUInt((uint)items.Length);
            if (items.Length == 0)
                return;
            int bytes = checked(items.Length * sizeof(T));
            Align(sizeof(T));
            Ensure(bytes);
            fixed (T* from = items)
                new ReadOnlySpan<byte>(from, bytes).CopyTo(new Span<byte>(_data, Count, bytes));
            Count += bytes;
        }

        public void WriteString(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                WriteByte(0);
                return;
            }

            int bytes = Encoding.UTF8.GetByteCount(value);
            WriteUInt((uint)bytes);
            Ensure(bytes);
            Count += Encoding.UTF8.GetBytes(value, new Span<byte>(_data, Count, bytes));
        }

        public void Append(ReadOnlySpan<byte> data)
        {
            Ensure(data.Length);
            data.CopyTo(new Span<byte>(_data, Count, data.Length));
            Count += data.Length;
        }

        public void PatchUInt16(int index, ushort value)
        {
            _data[index]     = (byte)value;
            _data[index + 1] = (byte)(value >> 8);
        }
    }

    /// <summary>Reads RPC arguments in place.</summary>
    public unsafe ref struct RpcReader
    {
        private readonly byte*              _ptr;
        private readonly ReadOnlySpan<byte> _data;
        private int                         _position;

        /// <summary>Over memory that stays put while it is read. Values and arrays are read in place, so
        /// a reader of arguments starts on a word.</summary>
        internal RpcReader(byte* data, int length, RpcContext context = default)
        {
            _ptr      = data;
            _data     = new ReadOnlySpan<byte>(data, length);
            _position = 0;
            Context   = context;
        }

        /// <summary>The call these arguments belong to.</summary>
        public RpcContext Context { get; }

        public int Remaining => _data.Length - _position;

        public uint ReadUInt()
        {
            uint value = 0;
            int  shift = 0;
            while (shift < 35)
            {
                if (_position >= _data.Length)
                    throw Malformed();
                byte b = _data[_position++];
                value |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    return value;
                shift += 7;
            }

            throw Malformed();
        }

        public int ReadWord()
        {
            uint value = ReadUInt();
            return unchecked((int)((value >> 1) ^ (uint)-(int)(value & 1)));
        }

        public bool ReadBool() => ReadByte() != 0;

        public byte ReadByte()
        {
            if (_position >= _data.Length)
                throw Malformed();
            return _data[_position++];
        }

        /// <summary>Bytes read so far.</summary>
        public int Position => _position;

        public ushort ReadUInt16()
        {
            if (Remaining < 2)
                throw Malformed();
            ushort value = (ushort)(_data[_position] | (_data[_position + 1] << 8));
            _position += 2;
            return value;
        }

        internal uint ReadFixedUInt32()
        {
            if (Remaining < 4)
                throw Malformed();
            uint value = (uint)(_data[_position] | (_data[_position + 1] << 8) | (_data[_position + 2] << 16) | (_data[_position + 3] << 24));
            _position += 4;
            return value;
        }

        public ReadOnlySpan<byte> ReadBytes(int count)
        {
            if ((uint)count > (uint)Remaining)
                throw Malformed();
            ReadOnlySpan<byte> result = _data.Slice(_position, count);
            _position += count;
            return result;
        }

        internal static int AlignMask(int size) => size >= 4 ? 3 : size == 2 ? 1 : 0;

        private void Align(int size)
        {
            int mask = AlignMask(size);
            _position = (_position + mask) & ~mask;
        }

        public T ReadBlittable<T>() where T : unmanaged
        {
            if (Remaining < sizeof(T))
                throw Malformed();
            T value;
            MemoryAllocation.Copy(&value, _ptr + _position, sizeof(T));
            _position += sizeof(T);
            return value;
        }

        /// <summary>A NetworkObject parameter, as the receiving behaviour sees it; null if it is not on this peer.</summary>
        public NetworkObject ReadObject(NetworkBehaviour receiver)
        {
            NetId id = ReadNetId(out _);
            return id.LocalIndex == 0 ? null : receiver.GetObject(new NetworkObjectRef { Id = id });
        }

        /// <summary>A behaviour parameter; null if it is not on this peer or is not a <typeparamref name="T"/>.</summary>
        public T ReadBehaviour<T>(NetworkBehaviour receiver) where T : NetworkBehaviour
        {
            NetId id = ReadNetId(out int behId);
            return id.LocalIndex == 0 ? null : receiver.GetBehaviour(new NetworkBehaviourRef<T> { Id = id, Behaviour = behId });
        }

        private NetId ReadNetId(out int behId)
        {
            behId = 0;
            byte flags = ReadByte();
            if (flags == 0)
                return default;
            if ((flags & 1) == 0 || (flags & ~0x0F) != 0)
                throw Malformed();
            uint birth = (flags & 2) != 0 ? ReadUInt() : 0;
            uint idx   = ReadUInt();
            uint gen   = (flags & 4) != 0 ? ReadUInt() : 1;
            if ((flags & 8) != 0)
                behId = (int)ReadUInt();
            return new NetId { BirthPeer = birth, LocalIndex = idx, Generation = gen };
        }

        public ReadOnlySpan<T> ReadArray<T>() where T : unmanaged
        {
            uint count = ReadUInt();
            if (count == 0)
                return ReadOnlySpan<T>.Empty;
            Align(sizeof(T));
            if ((long)count * sizeof(T) > Remaining)
                throw Malformed();
            var result = new ReadOnlySpan<T>(_ptr + _position, (int)count);
            _position += (int)count * sizeof(T);
            return result;
        }

        public string ReadString()
        {
            uint bytes = ReadUInt();
            if (bytes == 0)
                return string.Empty;
            if (bytes > (uint)Remaining)
                throw Malformed();
            string result = Encoding.UTF8.GetString(_data.Slice(_position, (int)bytes));
            _position += (int)bytes;
            return result;
        }

        private static MalformedRpcException Malformed() => new();
    }

    internal sealed class MalformedRpcException : InvalidOperationException
    {
        internal MalformedRpcException() : base("Malformed RPC.") { }
    }

    /// <summary>Main-thread dispatch state for woven RPCs. Dispatch sets the flag; the method clears it
    /// before running its body so nested RPC calls still serialize and send. Not for game code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class RpcExecution
    {
        public static bool Executing;
    }
}
