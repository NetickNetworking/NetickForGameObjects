using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;

namespace Netick
{
    /// <summary>A world's handle (NkWorldId): its slot and the slot's generation. Once the world is
    /// destroyed the id stays invalid, so a copy kept past that fails instead of reaching freed memory.
    /// The default names no world.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct NetickWorldId : IEquatable<NetickWorldId>
    {
        private readonly ulong _value; // the C struct's one Value: Index in the low half, Generation in the high

        public uint Index      { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (uint)_value; }
        public uint Generation { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (uint)(_value >> 32); }
        public bool IsNull     { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _value == 0; } // generations start at 1

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(NetickWorldId other) => _value == other._value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)          => obj is NetickWorldId other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int  GetHashCode()               => _value.GetHashCode();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetickWorldId a, NetickWorldId b) => a._value == b._value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetickWorldId a, NetickWorldId b) => a._value != b._value;
        public override string ToString() => $"world {Index}.{Generation}";
    }

    /// <summary>A frame stream's handle (NkFrameStreamId), as <see cref="NetickWorldId"/> is a world's.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct NetickFrameStreamId : IEquatable<NetickFrameStreamId>
    {
        private readonly ulong _value; // the C struct's one Value: Index in the low half, Generation in the high

        public uint Index      { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (uint)_value; }
        public uint Generation { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (uint)(_value >> 32); }
        public bool IsNull     { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _value == 0; } // generations start at 1

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(NetickFrameStreamId other) => _value == other._value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)                => obj is NetickFrameStreamId other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int  GetHashCode()                     => _value.GetHashCode();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetickFrameStreamId a, NetickFrameStreamId b) => a._value == b._value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetickFrameStreamId a, NetickFrameStreamId b) => a._value != b._value;
        public override string ToString() => $"frame stream {Index}.{Generation}";
    }

    /// <summary>Local handle into a world's entity table (NkEntityId).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct NetickEntityId : IEquatable<NetickEntityId>
    {
        private readonly ulong _value; // the C struct's one Value: Index in the low half, Generation in the high

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickEntityId(uint index, uint generation) => _value = index | (ulong)generation << 32;

        public uint Index      { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (uint)_value; }
        public uint Generation { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (uint)(_value >> 32); }
        public bool IsNull     { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _value == 0; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(NetickEntityId other) => _value == other._value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)           => obj is NetickEntityId other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int  GetHashCode()                => (int)(Index * 16777619u ^ Generation);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetickEntityId a, NetickEntityId b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetickEntityId a, NetickEntityId b) => !a.Equals(b);
        public override string ToString() => $"#{Index}.{Generation}";
    }

    /// <summary>An entity's net id (NkNetId): its identity, the same on every peer, unlike the world's own
    /// <see cref="NetickEntityId"/> handle.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetId : IEquatable<NetId>
    {
        public uint BirthPeer;
        public uint LocalIndex;
        public uint Generation;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool          Equals(NetId other) => BirthPeer == other.BirthPeer && LocalIndex == other.LocalIndex && Generation == other.Generation;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object obj)  => obj is NetId other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int  GetHashCode()       => (int)((BirthPeer * 16777619u ^ LocalIndex) * 16777619u ^ Generation);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetId a, NetId b) => a.Equals(b);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetId a, NetId b) => !a.Equals(b);
        public override string ToString() => $"{BirthPeer}:{LocalIndex}.{Generation}";
    }

    /// <summary>Injected backing allocator (NkAllocator). Leave zeroed for the C runtime.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickAllocator
    {
        public IntPtr Alloc;   // void* (*)(void* user, size_t size)
        public IntPtr Release; // void  (*)(void* user, void* ptr)
        public IntPtr User;
    }

    /// <summary>Injected job system for threading (NkJobSystem). Leave zeroed to run single-threaded; the
    /// host owns the threads (Unity Jobs etc.).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickJobSystem
    {
        public IntPtr Dispatch; // void (*)(void* user, NkJobFn fn, void* ctx, int count)
        public IntPtr User;
    }

    /// <summary>World configuration (NkConfig), passed by value across the ABI: field order and types match
    /// the C struct exactly. Start from <see cref="NetickWorld.DefaultConfig"/>. "Shared" settings must match
    /// on every peer of a session.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickConfigData
    {
        // Each C flag field is a private int behind a bool property, so the layout matches the C struct.

        public uint            LocalPeer;                    // this peer's id (0 = server in hub modes)
        public uint            LocalEpoch;                   // slot occupancy epoch: 0 on first occupancy, bumped (never back to 0) on reuse
        public ulong           ApplicationProtocol;          // game/schema fingerprint; every peer must match
        public int             MaxPeers;                     // peer namespace size; shared
        public int             MaxEntities;                  // per-peer namespace size; shared
        public int             MaxConnections;
        public int             MtuBytes;                     // per-tick datagram budget
        public UIntPtr         StateBlockBytes;              // state allocation block; one entity must fit; shared
        public UIntPtr         MetaBlockBytes;               // metadata allocation growth increment
        public int             MaxSnapshots;                 // retained snapshot capacity; at least 2
        public int             MaxPacketRecords;             // how long delayed packet confirmations stay usable, in ticks
        public int             LossWindowTicks;              // loss-measurement window, in ticks
        private int            _deltaEncoding;
        private int            _extraCompression;
        private int            _relay;
        private int            _acceptRemoteEntities;
        private int            _stateOwnershipRequests;
        public int             StateOwnershipRequestTicks;   // a pending state-ownership request lapses after this many ticks (default 60)
        public int             MaxGroups;                    // interest-group capacity; group 0 is global; shared
        public int             MaxRemoteGroupsPerPeer;       // proxy-directory budget per peer under the accept gate; <= 0 = MaxGroups
        private int            _syncDivisors;
        private int            _interpolation;
        private int            _retainRemoteState;
        public int             MaxStateBytesPerTick;         // max state payload bytes per tick (split across MtuBytes datagrams); <= 0 = one datagram
        public int             ReliableBufferBytes;          // bytes a reliable channel holds until acknowledged, and received ones until polled; <= 0 = 256 KB
        public int             ReliableMaxMsgBytes;          // max bytes in one application message
        public int             MaxReliableFragmentsPerTick;  // reliable fragments per tick; sizes a wire field, so shared
        public int             ReliableChannels;             // independent ordered channels, lower index first; shared
        public int             ReliableResendTicks;          // shortest wait before an unacknowledged fragment is resent
        private int            _reliableStateOverflow;
        public int             PoolChunkBytes;               // small-object pool backing chunk size
        private int            _multiThreading;
        public int             TickRate;                     // ticks per second (default 60)
        public float           DivisorCatchupSeconds;        // a denser divisor sheds its extra delay within this time (default 0.05)
        public float           ExtraInterpolationDelay;      // seconds added to the adaptive remote playback delay (default 0)
        public float           MaxInterpolationDelay;        // seconds the remote playback delay may reach, Extra included (default 0: no cap)
        public int             ClockMaxStepsPerFrame;        // simulation-clock catch-up cap (default 8); surplus is reported as NetickClock.Clamped
        public int             MaxPendingEvents;             // queued-event limit; <= 0 = 65536
        public ulong           MaxEventStateBytes;           // retained callback-state budget; 0 = 64 MiB
        public NetickAllocator Allocator;
        public NetickJobSystem Jobs;

        /// <summary>Encode changed state relative to what the receiver has (default); false syncs absolute values.</summary>
        public bool                         DeltaEncoding          { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _deltaEncoding != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _deltaEncoding = value ? 1 : 0; }
        /// <summary>With delta encoding: smaller updates for large entities at some serialization cost. On by
        /// default; shared.</summary>
        public bool                         ExtraCompression       { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _extraCompression != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _extraCompression = value ? 1 : 0; }
        /// <summary>Hub node: apply and republish proxies.</summary>
        public bool                         Relay                  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _relay != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _relay = value ? 1 : 0; }
        /// <summary>Symmetric authoring (default). False limits remote peers to allowed types in their own
        /// namespace and to entities they are the state owner of.</summary>
        public bool                         AcceptRemoteEntities   { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _acceptRemoteEntities != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _acceptRemoteEntities = value ? 1 : 0; }
        /// <summary>How this world, as state owner, answers state-ownership requests (default Grant);
        /// <see cref="NetickWorld.SetStateOwnershipRequests"/> overrides it per type.</summary>
        public NetickStateOwnershipRequests StateOwnershipRequests { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (NetickStateOwnershipRequests)_stateOwnershipRequests; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _stateOwnershipRequests = (int)value; }
        /// <summary>Per-entity, per-peer sync divisors, including narrowphase interest. Off by default, with no
        /// wire overhead; shared.</summary>
        public bool                         SyncDivisors           { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _syncDivisors != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _syncDivisors = value ? 1 : 0; }
        public bool                         Interpolation          { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _interpolation != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _interpolation = value ? 1 : 0; }
        /// <summary>Keep authoritative state for prediction, independently of encoding and rendering.</summary>
        public bool                         RetainRemoteState      { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _retainRemoteState != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _retainRemoteState = value ? 1 : 0; }
        /// <summary>Use reliable delivery to help large state backlogs through.</summary>
        public bool                         ReliableStateOverflow  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reliableStateOverflow != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _reliableStateOverflow = value ? 1 : 0; }
        /// <summary>Parallelize per-tick work through <see cref="Jobs"/>; workers need a thread-safe allocator.</summary>
        public bool                         MultiThreading         { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _multiThreading != 0; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _multiThreading = value ? 1 : 0; }
    }

    /// <summary>Opaque identity for one deterministic predicted creation.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickSpawnPredictionKey
    {
        public ulong Value;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickSpawnPredictionKey(ulong value) => Value = value;
    }

    /// <summary>Result of validating a remote peer's compatibility or preflight descriptor.</summary>
    public enum NetickCompatibilityResult
    {
        Compatible                  = 0,
        InvalidDescriptor           = 1,
        ProtocolMismatch            = 2,
        ConfigurationMismatch       = 3,
        ApplicationProtocolMismatch = 4
    }

    /// <summary>An outbound datagram (NkDatagram): a view into core memory, valid until the next pop or step.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickDatagram
    {
        public IntPtr Data; // const uint8_t*
        public int    Length;
    }

    public enum NetickSendResult
    {
        Queued            = 0,
        WouldBlock        = 1,
        TooLarge          = 2,
        InvalidConnection = 3,
        InvalidArgument   = 4,
        ConnectionClosing = 5,
        NoRecipients      = 6,
        Partial           = 7,
        WorldFailed       = 8
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetickSendReport
    {
        public NetickSendResult Result;
        public int              Queued, Backpressured, Rejected;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetickQueueInfo
    {
        public ulong ReliableBytes, ReliableCapacity; // what the channel holds against ReliableBufferBytes, and that limit
        public int   UnreliableBytes, UnreliableCapacity;
        public ulong ReliableBackpressure, UnreliableDropped;
    }

    public enum NetickWorldError
    {
        None            = 0,
        EventLimit      = 1,
        EventStateLimit = 2
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetickEventBatch
    {
        public ulong Token;
        public int   Count;
    }

    public enum NetickEventType
    {
        Spawned                     = 1,
        Despawned                   = 2,
        StateOwnerChanged           = 3, // Peer = the new state owner, or the grantee when this state owner hands off
        InterestChanged             = 4, // a proxy's visibility changed; see Visible
        InputOwnerChanged           = 6, // see InputOwner and PreviousInputOwner
        PredictedSpawnConfirmed     = 7,
        PredictedSpawnRejected      = 8,
        EnabledChanged              = 9,
        StateOwnershipRequested     = 10, // Explicit policy, on the state owner: Peer = the requester
        StateOwnershipRefused       = 11, // on the requester: Peer = the state owner that refused
        StateOwnershipRequestLapsed = 12 // on the requester: unanswered in time, or the entity was disabled
    }

    /// <summary>A discrete replication event drained through the world's event API. Read through a
    /// pointer from the core, so its fields are laid out byte for byte as NkEvent.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickEvent
    {
        public NetickEventType          Type;
        public NetickEntityId           Entity;
        public NetId                    NetId;
        public int                      EntityType;
        public uint                     Peer;               // Spawned/Despawned: the current state owner; StateOwnerChanged: the new state owner
        private int                     _visible;
        private int                     _enabled;
        public int                      InputOwner;         // InputOwnerChanged: the new input owner (-1 = none)
        public int                      PreviousInputOwner; // InputOwnerChanged: the one before it (-1 = none)
        public Tick                     PredictionTick;     // predicted-spawn result; Invalid for an ordinary Spawned
        public NetickSpawnPredictionKey PredictionKey;
        public IntPtr                   State;              // terminal event: final payload, valid through EndEventBatch/PopEvent
        public int                      StateBytes;         // readable rounded capacity at State
        public int                      Group;              // terminal event: final group (-1 for a prediction)
        private int                     _wasStateOwner;

        /// <summary>InterestChanged: the entity's new visibility to this peer.</summary>
        public bool Visible       { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _visible != 0; }
        /// <summary>The entity's effective enablement when the event was queued.</summary>
        public bool Enabled       { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _enabled != 0; }
        /// <summary>Terminal event: whether this world was the entity's state owner.</summary>
        public bool WasStateOwner { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _wasStateOwner != 0; }
    }

    /// <summary>Which snapshot timeline to sample (NkInterpSource).</summary>
    public enum NetickInterpSource
    {
        Auto   = 0, // Local for an entity this world is the state owner or input owner of, or a local predicted spawn; Remote otherwise
        Local  = 1, // this world's own per-tick snapshots
        Remote = 2
    }

    /// <summary>Bracketing snapshots for interpolation (NkInterp). The caller derives alpha from the
    /// fractional target tick: (target - FromTick) / (ToTick - FromTick).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickInterp
    {
        public IntPtr From;  // const uint8_t* into core-owned state history
        public IntPtr To;
        public Tick   FromTick;
        public Tick   ToTick;
        public float  Alpha; // set by TryInterpolate (anti-jitter playback); 0 from TrySample
    }

    /// <summary>The simulation clock's pacing (NkClock). Advisory: the core never acts on it; the
    /// integration runs the loop.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickClock
    {
        public Tick  TargetTick;     // the tick the local simulation should be on: sample input for it, predict to it
        public int   LeadTicks;      // TargetTick minus the pacer's newest complete tick, waiting or live: how far ahead this peer runs
        private int  _isFirstStep;
        private int  _isLastStep;
        public int   Clamped;        // ticks dropped by ClockMaxStepsPerFrame; > 0 means a hitch outran the cap
        public float Alpha;          // sub-tick remainder in [0,1): the local interpolation fraction
        public float ScaledInterval; // the tick interval being drained now (< 1/TickRate = catching up)

        /// <summary>The step just consumed was the first of this frame: reconcile here.</summary>
        public bool IsFirstStep { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _isFirstStep != 0; }
        /// <summary>The step just consumed was the last of this frame: build packets, and capture the local
        /// interpolation From here.</summary>
        public bool IsLastStep  { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _isLastStep != 0; }
    }

    /// <summary>Delivery class for a message (NkDelivery).</summary>
    public enum NetickDelivery
    {
        Unreliable = 0,
        Reliable   = 2 // reliable-ordered
    }

    /// <summary>Why the core wants a connection dropped (NkKickReason).</summary>
    public enum NetickKickReason
    {
        None             = 0,
        ReliableOverflow = 1, // messages this world had to forward did not fit ReliableBufferBytes: the peer is not keeping up
        Unauthorized     = 2, // the peer broke the accept gate, or sent another peer's message over a connection that is not a relay
        Malformed        = 3  // the peer's reliable messages do not parse: another build, or corrupted data
    }

    /// <summary>Entity-relative multicast targets for messages (NkMsgPeers).</summary>
    public enum NetickMessagePeers
    {
        StateOwner = 0, // the entity's current state owner (through the hub if needed)
        InputOwner = 1, // the entity's input owner
        Proxies    = 2, // interested connections, excluding the input owner and the state owner
        Everyone   = 3, // every active connection (entity ignored)
        Replay     = 4  // recorded only; no live recipient
    }

    /// <summary>What happens to an entity when its state owner leaves, registered per type with
    /// <see cref="NetickWorld.RegisterLeavePolicy"/>.</summary>
    public enum NetickStateOwnerLeave
    {
        Destroy        = 0, // default: despawn the entity
        TransferToHost = 1  // the session host becomes its state owner (world objects)
    }

    /// <summary>How a state owner answers state-ownership requests, per world and per type
    /// (<see cref="NetickWorld.SetStateOwnershipRequests"/>).</summary>
    public enum NetickStateOwnershipRequests
    {
        Grant    = 0, // default: grant the first request
        Refuse   = 1, // refuse every request
        Explicit = 2  // raise StateOwnershipRequested once per request; answer with Grant or Refuse
    }

    /// <summary>What happens to an entity when its input owner leaves.</summary>
    public enum NetickInputOwnerLeave
    {
        Keep    = 0, // default: clear the input owner; the entity lives
        Destroy = 1  // despawn the entity (player avatars)
    }

    /// <summary>A received message (NkMsg). Data points into core memory.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickMessage
    {
        public uint           Source;
        public uint           Target;
        public NetickDelivery Delivery;
        public IntPtr         Data; // const uint8_t*
        public int            Length;
    }

    /// <summary>Per-connection traffic and loss (NkConnStats). Rates are per tick (the core has no wall
    /// clock); multiply by the tick rate for per second.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickConnectionStats
    {
        public ulong BytesIn;            // cumulative datagram bytes received
        public ulong BytesOut;           // cumulative datagram bytes handed to the transport
        public ulong PacketsIn;
        public ulong PacketsOut;
        public float InLoss;             // 0..1: loss of the remote's packets toward this peer (measured)
        public float OutLoss;            // 0..1: loss of this peer's packets toward the remote (its report)
        public float AvgBytesInPerTick;  // smoothed
        public float AvgBytesOutPerTick;
        public float RttTicks;           // RTT in ticks (times the tick interval for seconds), including the
                                         // remote's send hold and stalls; 0 until measured
        public float RttJitterTicks;     // smoothed mean absolute deviation, in ticks
        // Arrival spacing and its jitter in seconds: In is measured here, Out is the remote's report. Zero
        // until Recv gets arrival timestamps and a report arrives.
        public float InArrivalMeanSeconds, InArrivalJitterSeconds;
        public float OutArrivalMeanSeconds, OutArrivalJitterSeconds;
        public float RemoteTickSeconds;  // the remote's own time per tick, as it reports it; 0 before a report
    }

    /// <summary>A diagnostic snapshot of a world's replication memory and live counts. Field order and
    /// types match the native ABI.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NetickMemoryInfo
    {
        public int   Entities, StateOwned, Proxies, Connections;
        public int   PendingEvents, EventStateBlocks;
        public ulong StateBytes, HistoryBytes, MetadataBytes;
        public ulong EventQueueBytes, EventStateBytes, TotalBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct NetickReplayWriterId
    {
        private readonly ulong _value;
        public bool IsNull { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _value == 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct NetickReplayReaderId
    {
        private readonly ulong _value;
        public bool IsNull { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _value == 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NetickReplayDesc
    {
        public ulong           ContentFingerprint;
        public byte*           GameVersion;
        public byte*           Metadata;
        public float           TickRate;
        public int             GameVersionBytes;
        public int             MetadataBytes;
        public int             Compress;
        public int             BlockBytes;
        public uint            StartTick;
        public NetickAllocator Allocator;
    }

    /// <summary>NkReplayInfo: what a recording holds. The pointers live as long as the reader or clip.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NetickReplayInfo
    {
        public ulong StateBlockBytes;
        public ulong ContentFingerprint;
        public byte* GameVersion;
        public byte* Metadata;
        public float TickRate;
        public uint  StartTick;
        public uint  LastTick;
        public int   FrameCount;
        public int   LongestKeyframeRun;
        public int   MaxEntities;
        public int   MaxPeers;
        public int   MaxGroups;
        public int   GameVersionBytes;
        public int   MetadataBytes;
        public int   Compressed;
        public int   Complete;
    }

    /// <summary>Raw P/Invoke entry points, in netick.h order; the header documents each one. C bool is
    /// byte here. Use <see cref="NetickWorld"/>.</summary>
    [SuppressUnmanagedCodeSecurity]
    internal static unsafe class NetickNative
    {
        // Named apart from any managed Netick.dll so the two never collide on case-insensitive filesystems.
        // Where a program holds its native code itself, it is a static library linked into it.
#if (UNITY_IOS || UNITY_TVOS || UNITY_VISIONOS || UNITY_WEBGL) && !UNITY_EDITOR
        public const string Lib = "__Internal";
#else
        public const string Lib = "netick_core";
#endif

        public const uint PeerEveryone = 0xFFFFFFFFu; // NK_PEER_EVERYONE
        public const uint PeerReplay   = 0xFFFFFFFEu; // NK_PEER_REPLAY

        public const uint AbiVersion = 109;

        private const CallingConvention Cdecl = CallingConvention.Cdecl;

        [UnmanagedFunctionPointer(Cdecl)]
        public delegate void AssertHandler(IntPtr message, IntPtr file, int line);

        [DllImport(Lib, EntryPoint = "NkVersion", CallingConvention = Cdecl)]
        public static extern uint Version();

        [DllImport(Lib, EntryPoint = "NkProtocolVersion", CallingConvention = Cdecl)]
        public static extern uint ProtocolVersion();

        [DllImport(Lib, EntryPoint = "NkSetAssertHandler", CallingConvention = Cdecl)]
        public static extern void SetAssertHandler(AssertHandler handler);

        [DllImport(Lib, EntryPoint = "NkConfigDefault", CallingConvention = Cdecl)]
        public static extern void ConfigDefault(NetickConfigData* config);

        [DllImport(Lib, EntryPoint = "NkConfigValidate", CallingConvention = Cdecl)]
        public static extern IntPtr ConfigValidate(NetickConfigData* config);

        [DllImport(Lib, EntryPoint = "NkCompatibilityBytes", CallingConvention = Cdecl)]
        public static extern int CompatibilityBytes();

        [DllImport(Lib, EntryPoint = "NkWorldWriteCompatibility", CallingConvention = Cdecl)]
        public static extern byte WorldWriteCompatibility(NetickWorldId world, byte* data, int capacity);

        [DllImport(Lib, EntryPoint = "NkWorldValidateCompatibility", CallingConvention = Cdecl)]
        public static extern int WorldValidateCompatibility(NetickWorldId world, byte* data, int length);

        [DllImport(Lib, EntryPoint = "NkCompatibilityResultString", CallingConvention = Cdecl)]
        public static extern IntPtr CompatibilityResultString(int result);

        [DllImport(Lib, EntryPoint = "NkCompatibilityWritePreflight", CallingConvention = Cdecl)]
        public static extern byte CompatibilityWritePreflight(ulong applicationProtocol, byte* data, int capacity);

        [DllImport(Lib, EntryPoint = "NkWorldValidatePreflight", CallingConvention = Cdecl)]
        public static extern int WorldValidatePreflight(NetickWorldId world, byte* data, int length);

        [DllImport(Lib, EntryPoint = "NkSessionConfigBytes", CallingConvention = Cdecl)]
        public static extern int SessionConfigBytes();

        [DllImport(Lib, EntryPoint = "NkWorldWriteSessionConfig", CallingConvention = Cdecl)]
        public static extern byte WorldWriteSessionConfig(NetickWorldId world, byte* data, int capacity);

        [DllImport(Lib, EntryPoint = "NkConfigReadSessionConfig", CallingConvention = Cdecl)]
        public static extern byte ConfigReadSessionConfig(NetickConfigData* config, byte* data, int length);

        [DllImport(Lib, EntryPoint = "NkWorldCreate", CallingConvention = Cdecl)]
        public static extern NetickWorldId WorldCreate(NetickConfigData* config);

        [DllImport(Lib, EntryPoint = "NkWorldDestroy", CallingConvention = Cdecl)]
        public static extern void WorldDestroy(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldIsValid", CallingConvention = Cdecl)]
        public static extern byte WorldIsValid(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldGetError", CallingConvention = Cdecl)]
        public static extern int WorldGetError(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldTick", CallingConvention = Cdecl)]
        public static extern uint WorldTick(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldSetTick", CallingConvention = Cdecl)]
        public static extern void WorldSetTick(NetickWorldId world, uint tick);

        [DllImport(Lib, EntryPoint = "NkWorldSetTickSeconds", CallingConvention = Cdecl)]
        public static extern void WorldSetTickSeconds(NetickWorldId world, float seconds);

        [DllImport(Lib, EntryPoint = "NkWorldMemoryInfo", CallingConvention = Cdecl)]
        public static extern void WorldMemoryInfo(NetickWorldId world, NetickMemoryInfo* outInfo);

        [DllImport(Lib, EntryPoint = "NkWorldStateBlockCount", CallingConvention = Cdecl)]
        public static extern int WorldStateBlockCount(NetickWorldId world, long* outBlockBytes);

        [DllImport(Lib, EntryPoint = "NkWorldCopyStateBlock", CallingConvention = Cdecl)]
        public static extern long WorldCopyStateBlock(NetickWorldId world, int index, byte* outBytes, long capacity);

        [DllImport(Lib, EntryPoint = "NkEntityCreate", CallingConvention = Cdecl)]
        public static extern NetickEntityId EntityCreate(
            NetickWorldId             world,
            int                       stateBytes,
            int                       inputOwnerOnlyBytes,
            int                       stateOwnerOnlyBytes,
            int                       type,
            int                       group,
            NetickSpawnPredictionKey* predictionKey);

        [DllImport(Lib, EntryPoint = "NkEntityCreatePredicted", CallingConvention = Cdecl)]
        public static extern NetickEntityId EntityCreatePredicted(
            NetickWorldId            world,
            int                      stateBytes,
            int                      inputOwnerOnlyBytes,
            int                      stateOwnerOnlyBytes,
            int                      type,
            long                     server,
            uint                     spawnTick,
            NetickSpawnPredictionKey predictionKey);

        [DllImport(Lib, EntryPoint = "NkEntityDestroy", CallingConvention = Cdecl)]
        public static extern void EntityDestroy(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityIsValid", CallingConvention = Cdecl)]
        public static extern byte EntityIsValid(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityIsReadable", CallingConvention = Cdecl)]
        public static extern byte EntityIsReadable(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityIsPredictedSpawn", CallingConvention = Cdecl)]
        public static extern byte EntityIsPredictedSpawn(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntitySetEnabled", CallingConvention = Cdecl)]
        public static extern void EntitySetEnabled(NetickWorldId world, NetickEntityId entity, byte enabled);

        [DllImport(Lib, EntryPoint = "NkEntityIsEnabled", CallingConvention = Cdecl)]
        public static extern byte EntityIsEnabled(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityType", CallingConvention = Cdecl)]
        public static extern int EntityType(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityNetId", CallingConvention = Cdecl)]
        public static extern byte EntityNetId(NetickWorldId world, NetickEntityId entity, NetId* netId);

        [DllImport(Lib, EntryPoint = "NkEntityFind", CallingConvention = Cdecl)]
        public static extern NetickEntityId EntityFind(NetickWorldId world, NetId* netId);

        [DllImport(Lib, EntryPoint = "NkEntityStateBytes", CallingConvention = Cdecl)]
        public static extern int EntityStateBytes(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityState", CallingConvention = Cdecl)]
        public static extern IntPtr EntityState(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityStateLocation", CallingConvention = Cdecl)]
        public static extern byte EntityStateLocation(NetickWorldId world, NetickEntityId entity, int* outBlock, long* outOffset);

        [DllImport(Lib, EntryPoint = "NkEntityInputOwnerOnlyBytes", CallingConvention = Cdecl)]
        public static extern int EntityInputOwnerOnlyBytes(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityStateOwnerOnlyBytes", CallingConvention = Cdecl)]
        public static extern int EntityStateOwnerOnlyBytes(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityIsStateOwner", CallingConvention = Cdecl)]
        public static extern byte EntityIsStateOwner(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityStateOwner", CallingConvention = Cdecl)]
        public static extern uint EntityStateOwner(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityRequestStateOwnership", CallingConvention = Cdecl)]
        public static extern byte EntityRequestStateOwnership(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityGrantStateOwnership", CallingConvention = Cdecl)]
        public static extern byte EntityGrantStateOwnership(NetickWorldId world, NetickEntityId entity, uint peer);

        [DllImport(Lib, EntryPoint = "NkEntityRefuseStateOwnership", CallingConvention = Cdecl)]
        public static extern byte EntityRefuseStateOwnership(NetickWorldId world, NetickEntityId entity, uint peer);

        [DllImport(Lib, EntryPoint = "NkEntityInputOwner", CallingConvention = Cdecl)]
        public static extern int EntityInputOwner(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntitySetInputOwner", CallingConvention = Cdecl)]
        public static extern void EntitySetInputOwner(NetickWorldId world, NetickEntityId entity, int peer);

        [DllImport(Lib, EntryPoint = "NkWorldRegisterLeavePolicy", CallingConvention = Cdecl)]
        public static extern void WorldRegisterLeavePolicy(NetickWorldId world, int type, int onStateOwnerLeave, int onInputOwnerLeave);

        [DllImport(Lib, EntryPoint = "NkWorldApplyPeerLeave", CallingConvention = Cdecl)]
        public static extern void WorldApplyPeerLeave(NetickWorldId world, uint peer, uint flags);

        [DllImport(Lib, EntryPoint = "NkWorldPurgePeerNamespace", CallingConvention = Cdecl)]
        public static extern void WorldPurgePeerNamespace(NetickWorldId world, uint peer);

        [DllImport(Lib, EntryPoint = "NkWorldRegisterStateStride", CallingConvention = Cdecl)]
        public static extern void WorldRegisterStateStride(NetickWorldId world, int type, int strideBytes);

        [DllImport(Lib, EntryPoint = "NkWorldAllowRemoteType", CallingConvention = Cdecl)]
        public static extern void WorldAllowRemoteType(NetickWorldId world, int type, int maxStateBytes, int maxPerPeer);

        [DllImport(Lib, EntryPoint = "NkWorldSetAcceptRemoteEntities", CallingConvention = Cdecl)]
        public static extern void WorldSetAcceptRemoteEntities(NetickWorldId world, byte accept);

        [DllImport(Lib, EntryPoint = "NkWorldRelayType", CallingConvention = Cdecl)]
        public static extern void WorldRelayType(NetickWorldId world, int type, byte relay);

        [DllImport(Lib, EntryPoint = "NkWorldSetStateOwnershipRequests", CallingConvention = Cdecl)]
        public static extern void WorldSetStateOwnershipRequests(NetickWorldId world, int type, int policy);

        [DllImport(Lib, EntryPoint = "NkEntityGroup", CallingConvention = Cdecl)]
        public static extern int EntityGroup(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntitySetGroup", CallingConvention = Cdecl)]
        public static extern void EntitySetGroup(NetickWorldId world, NetickEntityId entity, int group);

        [DllImport(Lib, EntryPoint = "NkWorldGroupEntities", CallingConvention = Cdecl)]
        public static extern int WorldGroupEntities(NetickWorldId world, int group, NetickEntityId* entities, int capacity);

        [DllImport(Lib, EntryPoint = "NkConnectionSetGroupInterest", CallingConvention = Cdecl)]
        public static extern void ConnectionSetGroupInterest(NetickWorldId world, long conn, int group, byte interested);

        [DllImport(Lib, EntryPoint = "NkConnectionGroupInterest", CallingConvention = Cdecl)]
        public static extern byte ConnectionGroupInterest(NetickWorldId world, long conn, int group);

        [DllImport(Lib, EntryPoint = "NkEntitySetSyncDivisor", CallingConvention = Cdecl)]
        public static extern void EntitySetSyncDivisor(NetickWorldId world, NetickEntityId entity, uint peer, int divisor);

        [DllImport(Lib, EntryPoint = "NkEntitySyncDivisor", CallingConvention = Cdecl)]
        public static extern int EntitySyncDivisor(NetickWorldId world, NetickEntityId entity, uint peer);

        [DllImport(Lib, EntryPoint = "NkEntitySetNarrowphaseInterest", CallingConvention = Cdecl)]
        public static extern void EntitySetNarrowphaseInterest(NetickWorldId world, NetickEntityId entity, uint peer, byte interested);

        [DllImport(Lib, EntryPoint = "NkEntityNarrowphaseInterest", CallingConvention = Cdecl)]
        public static extern byte EntityNarrowphaseInterest(NetickWorldId world, NetickEntityId entity, uint peer);

        [DllImport(Lib, EntryPoint = "NkWorldAddConnection", CallingConvention = Cdecl)]
        public static extern long WorldAddConnection(NetickWorldId world, uint remotePeer);

        [DllImport(Lib, EntryPoint = "NkWorldRemoveConnection", CallingConvention = Cdecl)]
        public static extern void WorldRemoveConnection(NetickWorldId world, long conn);

        [DllImport(Lib, EntryPoint = "NkConnectionIsValid", CallingConvention = Cdecl)]
        public static extern byte ConnectionIsValid(NetickWorldId world, long conn);

        [DllImport(Lib, EntryPoint = "NkConnectionSetRelay", CallingConvention = Cdecl)]
        public static extern void ConnectionSetRelay(NetickWorldId world, long conn, byte on);

        [DllImport(Lib, EntryPoint = "NkConnectionIsRelay", CallingConvention = Cdecl)]
        public static extern byte ConnectionIsRelay(NetickWorldId world, long conn);

        [DllImport(Lib, EntryPoint = "NkConnectionKickReason", CallingConvention = Cdecl)]
        public static extern int ConnectionKickReason(NetickWorldId world, long conn);

        [DllImport(Lib, EntryPoint = "NkWorldNextKick", CallingConvention = Cdecl)]
        public static extern byte WorldNextKick(NetickWorldId world, int* cursor, long* outConn, int* outReason);

        [DllImport(Lib, EntryPoint = "NkConnectionTick", CallingConvention = Cdecl)]
        public static extern uint ConnectionTick(NetickWorldId world, long conn);

        [DllImport(Lib, EntryPoint = "NkConnectionInterpolate", CallingConvention = Cdecl)]
        public static extern byte ConnectionInterpolate(NetickWorldId world, long conn, NetickInterp* outInterp);

        [DllImport(Lib, EntryPoint = "NkConnectionStats", CallingConvention = Cdecl)]
        public static extern void ConnectionStats(NetickWorldId world, long conn, NetickConnectionStats* outStats);

        [DllImport(Lib, EntryPoint = "NkWorldStep", CallingConvention = Cdecl)]
        public static extern void WorldStep(NetickWorldId world, byte buildPackets);

        [DllImport(Lib, EntryPoint = "NkConnectionPopSend", CallingConvention = Cdecl)]
        public static extern byte ConnectionPopSend(NetickWorldId world, long conn, NetickDatagram* outDatagram);

        [DllImport(Lib, EntryPoint = "NkWorldPopSend", CallingConvention = Cdecl)]
        public static extern byte WorldPopSend(NetickWorldId world, int* cursor, long* conn, NetickDatagram* outDatagram);

        [DllImport(Lib, EntryPoint = "NkConnectionRecv", CallingConvention = Cdecl)]
        public static extern void ConnectionRecv(NetickWorldId world, long conn, IntPtr data, int length, double arrivalTime);

        [DllImport(Lib, EntryPoint = "NkWorldReleaseReceived", CallingConvention = Cdecl)]
        public static extern void WorldReleaseReceived(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldBeginEventBatch", CallingConvention = Cdecl)]
        public static extern byte WorldBeginEventBatch(NetickWorldId world, NetickEventBatch* batch);

        [DllImport(Lib, EntryPoint = "NkWorldEventAt", CallingConvention = Cdecl)]
        public static extern byte WorldEventAt(NetickWorldId world, NetickEventBatch* batch, int index, NetickEvent* outEvent);

        [DllImport(Lib, EntryPoint = "NkWorldEndEventBatch", CallingConvention = Cdecl)]
        public static extern byte WorldEndEventBatch(NetickWorldId world, NetickEventBatch* batch);

        [DllImport(Lib, EntryPoint = "NkWorldPeekEvent", CallingConvention = Cdecl)]
        public static extern byte WorldPeekEvent(NetickWorldId world, NetickEvent* outEvent);

        [DllImport(Lib, EntryPoint = "NkWorldPopEvent", CallingConvention = Cdecl)]
        public static extern void WorldPopEvent(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldPollEvent", CallingConvention = Cdecl)]
        public static extern byte WorldPollEvent(NetickWorldId world, NetickEvent* outEvent);

        [DllImport(Lib, EntryPoint = "NkEntityRecvTick", CallingConvention = Cdecl)]
        public static extern uint EntityRecvTick(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkEntityArrivedInFirstTick", CallingConvention = Cdecl)]
        public static extern byte EntityArrivedInFirstTick(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkWorldPollRecvEntity", CallingConvention = Cdecl)]
        public static extern byte WorldPollRecvEntity(NetickWorldId world, NetickEntityId* outEntity);

        [DllImport(Lib, EntryPoint = "NkEntityRemoteState", CallingConvention = Cdecl)]
        public static extern IntPtr EntityRemoteState(NetickWorldId world, NetickEntityId entity, uint* outTick);

        [DllImport(Lib, EntryPoint = "NkEntityRestoreRemote", CallingConvention = Cdecl)]
        public static extern void EntityRestoreRemote(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkWorldDetectLocalWrites", CallingConvention = Cdecl)]
        public static extern void WorldDetectLocalWrites(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldRevertLocalWrites", CallingConvention = Cdecl)]
        public static extern void WorldRevertLocalWrites(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldPollLocalWrite", CallingConvention = Cdecl)]
        public static extern byte WorldPollLocalWrite(NetickWorldId world, NetickEntityId* outEntity);

        [DllImport(Lib, EntryPoint = "NkWorldClearLocalWrites", CallingConvention = Cdecl)]
        public static extern void WorldClearLocalWrites(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldNextLocalWrite", CallingConvention = Cdecl)]
        public static extern byte WorldNextLocalWrite(NetickWorldId world, int* cursor, NetickEntityId* outEntity);

        [DllImport(Lib, EntryPoint = "NkInputCreate", CallingConvention = Cdecl)]
        public static extern NetickEntityId InputCreate(NetickWorldId world, int rowBytes, int localPlayers, int ringTicks, int type, int group);

        [DllImport(Lib, EntryPoint = "NkInputStateStride", CallingConvention = Cdecl)]
        public static extern int InputStateStride(int rowBytes, int localPlayers);

        [DllImport(Lib, EntryPoint = "NkInputWrite", CallingConvention = Cdecl)]
        public static extern void InputWrite(NetickWorldId world, NetickEntityId entity, uint targetTick, IntPtr row);

        [DllImport(Lib, EntryPoint = "NkInputFetch", CallingConvention = Cdecl)]
        public static extern byte InputFetch(NetickWorldId world, NetickEntityId entity, uint tick, int playerIndex, IntPtr* outBytes, byte* outDuplicated);

        [DllImport(Lib, EntryPoint = "NkInputRowBytes", CallingConvention = Cdecl)]
        public static extern int InputRowBytes(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkWorldClockAdvance", CallingConvention = Cdecl)]
        public static extern void WorldClockAdvance(NetickWorldId world, long pacer, float deltaSeconds);

        [DllImport(Lib, EntryPoint = "NkWorldClockStep", CallingConvention = Cdecl)]
        public static extern byte WorldClockStep(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkWorldClock", CallingConvention = Cdecl)]
        public static extern byte WorldClock(NetickWorldId world, NetickClock* outClock);

        [DllImport(Lib, EntryPoint = "NkEntitySample", CallingConvention = Cdecl)]
        public static extern byte EntitySample(NetickWorldId world, NetickEntityId entity, int source, uint targetTick, NetickInterp* outInterp);

        [DllImport(Lib, EntryPoint = "NkWorldRenderAdvance", CallingConvention = Cdecl)]
        public static extern void WorldRenderAdvance(NetickWorldId world, float deltaSeconds);

        [DllImport(Lib, EntryPoint = "NkWorldCaptureLocalFrom", CallingConvention = Cdecl)]
        public static extern void WorldCaptureLocalFrom(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkEntityInterpolate", CallingConvention = Cdecl)]
        public static extern byte EntityInterpolate(NetickWorldId world, NetickEntityId entity, int source, NetickInterp* outInterp);

        [DllImport(Lib, EntryPoint = "NkEntityRenderTick", CallingConvention = Cdecl)]
        public static extern uint EntityRenderTick(NetickWorldId world, NetickEntityId entity);

        [DllImport(Lib, EntryPoint = "NkConnectionQueueInfo", CallingConvention = Cdecl)]
        public static extern byte ConnectionQueueInfo(NetickWorldId world, long conn, int channel, NetickQueueInfo* info);

        [DllImport(Lib, EntryPoint = "NkConnectionSendMsg", CallingConvention = Cdecl)]
        public static extern int ConnectionSendMsg(NetickWorldId world, long conn, uint target, int delivery, int channel, IntPtr data, int length, ulong token);

        [DllImport(Lib, EntryPoint = "NkWorldSendMsg", CallingConvention = Cdecl)]
        public static extern int WorldSendMsg(NetickWorldId world, int peers, NetickEntityId entity, int delivery, int channel, IntPtr data, int length, ulong token, NetickSendReport* outReport);

        [DllImport(Lib, EntryPoint = "NkWorldSetReplayRecording", CallingConvention = Cdecl)]
        public static extern void WorldSetReplayRecording(NetickWorldId world, byte on);

        [DllImport(Lib, EntryPoint = "NkConnectionPollMsg", CallingConvention = Cdecl)]
        public static extern byte ConnectionPollMsg(NetickWorldId world, long conn, NetickMessage* outMsg);

        [DllImport(Lib, EntryPoint = "NkWorldPollMsg", CallingConvention = Cdecl)]
        public static extern byte WorldPollMsg(NetickWorldId world, int* cursor, long* conn, NetickMessage* outMsg);

        [DllImport(Lib, EntryPoint = "NkConnectionPollDelivered", CallingConvention = Cdecl)]
        public static extern byte ConnectionPollDelivered(NetickWorldId world, long conn, ulong* outToken);

        [DllImport(Lib, EntryPoint = "NkFrameImageBytes", CallingConvention = Cdecl)]
        public static extern int FrameImageBytes(NetickWorldId world);

        [DllImport(Lib, EntryPoint = "NkFrameCaptureImage", CallingConvention = Cdecl)]
        public static extern int FrameCaptureImage(NetickWorldId world, IntPtr outImage, int capacity);

        [DllImport(Lib, EntryPoint = "NkFrameEncodeBound", CallingConvention = Cdecl)]
        public static extern int FrameEncodeBound(NetickWorldId world, int imageLength);

        [DllImport(Lib, EntryPoint = "NkFrameEncodeKeyframe", CallingConvention = Cdecl)]
        public static extern int FrameEncodeKeyframe(NetickWorldId world, IntPtr image, int imageLength, IntPtr buffer, int capacity);

        [DllImport(Lib, EntryPoint = "NkFrameEncodeDelta", CallingConvention = Cdecl)]
        public static extern int FrameEncodeDelta(NetickWorldId world, IntPtr image, int imageLength, IntPtr previous, int previousLength, IntPtr buffer, int capacity);

        [DllImport(Lib, EntryPoint = "NkFrameDecodeKeyframe", CallingConvention = Cdecl)]
        public static extern int FrameDecodeKeyframe(IntPtr buffer, int length, IntPtr outImage, int capacity, int* outMsgOffset);

        [DllImport(Lib, EntryPoint = "NkFrameDecodeDelta", CallingConvention = Cdecl)]
        public static extern int FrameDecodeDelta(IntPtr buffer, int length, IntPtr previous, int previousLength, IntPtr outImage, int capacity, int* outMsgOffset);

        [DllImport(Lib, EntryPoint = "NkFrameApply", CallingConvention = Cdecl)]
        public static extern int FrameApply(NetickWorldId world, IntPtr image, int imageLength);

        [DllImport(Lib, EntryPoint = "NkFrameBackfill", CallingConvention = Cdecl)]
        public static extern int FrameBackfill(NetickWorldId world, IntPtr image, int imageLength, uint stateOwner);

        [DllImport(Lib, EntryPoint = "NkFrameReplayApply", CallingConvention = Cdecl)]
        public static extern int FrameReplayApply(NetickWorldId world, IntPtr image, int imageLength, IntPtr previous, int previousLength, uint tick, byte teleport);

        [DllImport(Lib, EntryPoint = "NkFrameSetUserData", CallingConvention = Cdecl)]
        public static extern void FrameSetUserData(NetickWorldId world, IntPtr data, int bytes);

        [DllImport(Lib, EntryPoint = "NkFrameUserData", CallingConvention = Cdecl)]
        public static extern IntPtr FrameUserData(NetickWorldId world, int* bytes);

        [DllImport(Lib, EntryPoint = "NkFrameStreamCreate", CallingConvention = Cdecl)]
        public static extern NetickFrameStreamId FrameStreamCreate(NetickWorldId world, int keyframeInterval, int ringFrames);

        [DllImport(Lib, EntryPoint = "NkFrameStreamDestroy", CallingConvention = Cdecl)]
        public static extern void FrameStreamDestroy(NetickFrameStreamId stream);

        [DllImport(Lib, EntryPoint = "NkFrameStreamIsValid", CallingConvention = Cdecl)]
        public static extern byte FrameStreamIsValid(NetickFrameStreamId stream);

        [DllImport(Lib, EntryPoint = "NkFrameStreamExcludePrivate", CallingConvention = Cdecl)]
        public static extern void FrameStreamExcludePrivate(NetickFrameStreamId stream, byte exclude);

        [DllImport(Lib, EntryPoint = "NkFrameStreamRecord", CallingConvention = Cdecl)]
        public static extern int FrameStreamRecord(NetickFrameStreamId stream, NetickWorldId world, uint tick);

        [DllImport(Lib, EntryPoint = "NkFrameStreamLastFrame", CallingConvention = Cdecl)]
        public static extern byte FrameStreamLastFrame(NetickFrameStreamId stream, IntPtr* outBytes, int* outLength, uint* outTick, byte* outIsKeyframe);

        [DllImport(Lib, EntryPoint = "NkFrameStreamForceKeyframe", CallingConvention = Cdecl)]
        public static extern void FrameStreamForceKeyframe(NetickFrameStreamId stream);

        [DllImport(Lib, EntryPoint = "NkFrameStreamClear", CallingConvention = Cdecl)]
        public static extern void FrameStreamClear(NetickFrameStreamId stream);

        [DllImport(Lib, EntryPoint = "NkFrameStreamSeek", CallingConvention = Cdecl)]
        public static extern int FrameStreamSeek(NetickFrameStreamId stream, NetickWorldId playWorld, uint targetTick);

        [DllImport(Lib, EntryPoint = "NkFrameStreamAdvance", CallingConvention = Cdecl)]
        public static extern int FrameStreamAdvance(NetickFrameStreamId stream, NetickWorldId playWorld, uint targetTick);

        [DllImport(Lib, EntryPoint = "NkFrameStreamNextMessage", CallingConvention = Cdecl)]
        public static extern byte FrameStreamNextMessage(NetickFrameStreamId stream, int* cursor, IntPtr* data, int* length);

        [DllImport(Lib, EntryPoint = "NkFrameStreamAppend", CallingConvention = Cdecl)]
        public static extern byte FrameStreamAppend(NetickFrameStreamId stream, IntPtr frame, int length, uint tick);

        [DllImport(Lib, EntryPoint = "NkFrameStreamFrameAt", CallingConvention = Cdecl)]
        public static extern int FrameStreamFrameAt(NetickFrameStreamId stream, uint tick);

        [DllImport(Lib, EntryPoint = "NkFrameStreamSetRing", CallingConvention = Cdecl)]
        public static extern void FrameStreamSetRing(NetickFrameStreamId stream, int ringFrames);

        [DllImport(Lib, EntryPoint = "NkFrameStreamFrameCount", CallingConvention = Cdecl)]
        public static extern int FrameStreamFrameCount(NetickFrameStreamId stream);

        [DllImport(Lib, EntryPoint = "NkFrameStreamData", CallingConvention = Cdecl)]
        public static extern IntPtr FrameStreamData(NetickFrameStreamId stream);

        [DllImport(Lib, EntryPoint = "NkFrameStreamSize", CallingConvention = Cdecl)]
        public static extern int FrameStreamSize(NetickFrameStreamId stream);

        [DllImport(Lib, EntryPoint = "NkFrameStreamFrameInfo", CallingConvention = Cdecl)]
        public static extern byte FrameStreamFrameInfo(NetickFrameStreamId stream, int index, uint* outTick, int* outOffset, int* outLength, byte* outIsKeyframe);

        [DllImport(Lib, EntryPoint = "NkReplayWriterCreate", CallingConvention = Cdecl)]
        public static extern NetickReplayWriterId ReplayWriterCreate(NetickConfigData* config, NetickReplayDesc* desc);

        [DllImport(Lib, EntryPoint = "NkReplayWriterDestroy", CallingConvention = Cdecl)]
        public static extern void ReplayWriterDestroy(NetickReplayWriterId writer);

        [DllImport(Lib, EntryPoint = "NkReplayWriterWrite", CallingConvention = Cdecl)]
        public static extern byte ReplayWriterWrite(NetickReplayWriterId writer, byte* frame, int length, uint tick, byte isKeyframe);

        [DllImport(Lib, EntryPoint = "NkReplayWriterClose", CallingConvention = Cdecl)]
        public static extern void ReplayWriterClose(NetickReplayWriterId writer);

        [DllImport(Lib, EntryPoint = "NkReplayWriterPop", CallingConvention = Cdecl)]
        public static extern byte ReplayWriterPop(NetickReplayWriterId writer, IntPtr* outBytes, int* outLength);

        [DllImport(Lib, EntryPoint = "NkReplayReaderCreate", CallingConvention = Cdecl)]
        public static extern NetickReplayReaderId ReplayReaderCreate(long fileBytes, byte infoOnly, NetickAllocator* allocator);

        [DllImport(Lib, EntryPoint = "NkReplayReaderDestroy", CallingConvention = Cdecl)]
        public static extern void ReplayReaderDestroy(NetickReplayReaderId reader);

        [DllImport(Lib, EntryPoint = "NkReplayReaderNeed", CallingConvention = Cdecl)]
        public static extern byte ReplayReaderNeed(NetickReplayReaderId reader, long* outOffset, int* outLength);

        [DllImport(Lib, EntryPoint = "NkReplayReaderSupply", CallingConvention = Cdecl)]
        public static extern byte ReplayReaderSupply(NetickReplayReaderId reader, long offset, byte* bytes, int length);

        [DllImport(Lib, EntryPoint = "NkReplayReaderInfo", CallingConvention = Cdecl)]
        public static extern byte ReplayReaderInfo(NetickReplayReaderId reader, NetickReplayInfo* outInfo);

        [DllImport(Lib, EntryPoint = "NkReplayReaderFrameAt", CallingConvention = Cdecl)]
        public static extern int ReplayReaderFrameAt(NetickReplayReaderId reader, uint tick);

        [DllImport(Lib, EntryPoint = "NkReplayReaderKeyframeOf", CallingConvention = Cdecl)]
        public static extern int ReplayReaderKeyframeOf(NetickReplayReaderId reader, int frame);

        [DllImport(Lib, EntryPoint = "NkReplayReaderReadFrom", CallingConvention = Cdecl)]
        public static extern void ReplayReaderReadFrom(NetickReplayReaderId reader, int frame);

        [DllImport(Lib, EntryPoint = "NkReplayReaderTake", CallingConvention = Cdecl)]
        public static extern int ReplayReaderTake(NetickReplayReaderId reader, int frame, IntPtr* outBytes, int* outLength, uint* outTick);

        [DllImport(Lib, EntryPoint = "NkCompareBytes", CallingConvention = Cdecl)]
        public static extern int CompareBytes(byte* a, byte* b, int bytes);
    }
}
