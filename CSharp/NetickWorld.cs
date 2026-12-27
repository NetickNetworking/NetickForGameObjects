using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Netick
{
    /// <summary>A native world, named by its id: a value you may copy freely, into a field, a job or an ECS component.
    /// Dispose it once (or with a `using`) to free the core. After that every copy fails safely: its calls fail as for
    /// a missing world, and <see cref="IsValid"/> is false. A world nobody disposes stays allocated until the process
    /// ends.
    ///
    /// <para>Every method forwards straight to the C core, and the world keeps no state of its own: the spans it
    /// returns point into core memory. Simulation and game behaviour live in the integration.</para></summary>
    public unsafe struct NetickWorld : IDisposable
    {
        // Conventions: yes/no is bool; a lookup with out values is Try..., and a queue drain or cursor walk is
        // Poll/Pop/Peek/Next, as in the C API. Per-entity and per-connection methods take the handle first and are
        // named by what they return; sizes are ...Bytes; peer ids are NetworkPlayerId, except message addresses (uint,
        // for PeerEveryone/PeerReplay).

        private NetickWorldId _id;
        private NetickWorldId ValidId { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => !_id.IsNull ? _id : throw new ObjectDisposedException(nameof(NetickWorld)); }

        /// <summary>Broadcast message target (NK_PEER_EVERYONE).</summary>
        public const uint PeerEveryone      = 0xFFFFFFFFu;
        /// <summary>Replay-only message target (NK_PEER_REPLAY).</summary>
        public const uint PeerReplay        = 0xFFFFFFFEu;
        /// <summary>No connection (NK_INVALID_CONN). <see cref="AddConnection"/> returns it on failure, and
        /// <see cref="ClockAdvance"/> takes it to free-run.</summary>
        public const long InvalidConnection = -1;

        /// <summary>Defaults matching NkConfigDefault(); start every configuration from them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetickConfigData DefaultConfig()
        {
            EnsureVersion();
            NetickConfigData config;
            NetickNative.ConfigDefault(&config);
            return config;
        }

        /// <summary>The version of the Netick SDK.</summary>
        public const string SdkVersion = "0.5.10";

        /// <summary>The core packet protocol implemented by this build.</summary>
        public static uint ProtocolVersion
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                EnsureVersion();
                return NetickNative.ProtocolVersion();
            }
        }

        private static NetickNative.AssertHandler  _assertThunk;   // kept alive: the core holds its address
        private static Action<string, string, int> _assertFailed;

        /// <summary>Be told when an internal check of the core fails, with the message, source file and
        /// line, just before the core ends the process. For hosts that hide the process's error
        /// output. One handler per process; null clears it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SetAssertHandler(Action<string, string, int> handler)
        {
            EnsureVersion();
            _assertFailed = handler;
            if (handler != null)
                _assertThunk ??= OnAssert;
            NetickNative.SetAssertHandler(handler != null ? _assertThunk : null);
        }

#if UNITY_5_3_OR_NEWER
        [AOT.MonoPInvokeCallback(typeof(NetickNative.AssertHandler))]
#endif
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void OnAssert(IntPtr message, IntPtr file, int line)
            => _assertFailed?.Invoke(Marshal.PtrToStringAnsi(message), Marshal.PtrToStringAnsi(file), line);

        private static bool _versionChecked;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EnsureVersion()
        {
            if (_versionChecked)
                return;
            uint native = NetickNative.Version();
            if (native != NetickNative.AbiVersion)
                throw new InvalidOperationException(
                    $"netick_core ABI mismatch: native library is v{native}, this binding expects " +
                    $"v{NetickNative.AbiVersion} — update the native library and the C# binding together.");
            _versionChecked = true;
        }

        /// <summary>Validate a configuration without allocating a world.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryValidateConfig(in NetickConfigData config, out string error)
        {
            EnsureVersion();
            NetickConfigData copy = config;
            IntPtr           p    = NetickNative.ConfigValidate(&copy);
            error = p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p);
            return p == IntPtr.Zero;
        }

        /// <summary>Exact byte count of a connection compatibility descriptor.</summary>
        public static int CompatibilityBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                EnsureVersion();
                return NetickNative.CompatibilityBytes();
            }
        }

        /// <summary>Write the fixed descriptor a transport must exchange before reporting a peer as
        /// connected: <see cref="CompatibilityBytes"/> bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteCompatibility(Span<byte> destination)
        {
            fixed (byte* p = destination)
                return NetickNative.WorldWriteCompatibility(ValidId, p, destination.Length) != 0;
        }

        /// <summary>Check a remote peer's compatibility descriptor against this world.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickCompatibilityResult ValidateCompatibility(ReadOnlySpan<byte> data)
        {
            fixed (byte* p = data)
                return (NetickCompatibilityResult)NetickNative.WorldValidateCompatibility(ValidId, p, data.Length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string CompatibilityResultText(NetickCompatibilityResult result)
        {
            EnsureVersion();
            return Marshal.PtrToStringAnsi(NetickNative.CompatibilityResultString((int)result));
        }

        /// <summary>The descriptor a member writes before it has a world, when it takes its session's
        /// settings from the session: it holds the protocol and application only. Never admit a
        /// connection on a preflight alone.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WritePreflight(ulong applicationProtocol, Span<byte> destination)
        {
            EnsureVersion();
            fixed (byte* p = destination)
                return NetickNative.CompatibilityWritePreflight(applicationProtocol, p, destination.Length) != 0;
        }

        /// <summary>Check a remote member's preflight descriptor against this world.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickCompatibilityResult ValidatePreflight(ReadOnlySpan<byte> data)
        {
            fixed (byte* p = data)
                return (NetickCompatibilityResult)NetickNative.WorldValidatePreflight(ValidId, p, data.Length);
        }

        /// <summary>Byte count of the session settings every member of a session shares.</summary>
        public static int SessionConfigBytes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                EnsureVersion();
                return NetickNative.SessionConfigBytes();
            }
        }

        /// <summary>Write this world's session settings: <see cref="SessionConfigBytes"/> bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool WriteSessionConfig(Span<byte> destination)
        {
            fixed (byte* p = destination)
                return NetickNative.WorldWriteSessionConfig(ValidId, p, destination.Length) != 0;
        }

        /// <summary>Read a session's settings over <paramref name="config"/>, keeping every other field.
        /// False leaves it unchanged: malformed, another protocol, or values the core refuses.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ReadSessionConfig(ref NetickConfigData config, ReadOnlySpan<byte> data)
        {
            EnsureVersion();
            fixed (byte* p = data)
            fixed (NetickConfigData* c = &config)
                return NetickNative.ConfigReadSessionConfig(c, p, data.Length) != 0;
        }

        public NetickWorld(in NetickConfigData config)
        {
            EnsureVersion();
            if (!TryValidateConfig(in config, out string error))
                throw new ArgumentException($"Invalid NetickConfigData: {error}", nameof(config));
            NetickConfigData copy = config;
            _id = NetickNative.WorldCreate(&copy);
            if (_id.IsNull)
                throw new InvalidOperationException("WorldCreate failed: out of memory, or NK_MAX_WORLDS worlds exist");
        }

        /// <summary>The native world's id.</summary>
        public NetickWorldId Id { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _id; }

        /// <summary>Whether the world still exists: false for the default value and, on every copy, once
        /// it is disposed.</summary>
        public bool IsValid { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => NetickNative.WorldIsValid(_id) != 0; }

        /// <summary>Free the core world. Every copy of this value then fails safely.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (!_id.IsNull)
            {
                NetickNative.WorldDestroy(_id);
                _id = default;
            }
        }

        /// <summary>The world's sticky fatal error; None while healthy.</summary>
        public NetickWorldError Error { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (NetickWorldError)NetickNative.WorldGetError(ValidId); }

        /// <summary>Stop the session on a fatal world error; queued lifecycle loss is never hidden.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ThrowIfFailed()
        {
            var error = Error;
            if (error != NetickWorldError.None)
                throw new InvalidOperationException($"Netick world failed: {error}. Dispose this world.");
        }

        /// <summary>The replication tick <see cref="Step"/> advances.</summary>
        public Tick Tick { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Tick.FromNative(NetickNative.WorldTick(ValidId)); }

        /// <summary>Set the replication tick: before the first step, or later while the world has no connections, as a host
        /// migration's successor moving onto its old host's ticks does.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetTick(Tick tick) => NetickNative.WorldSetTick(ValidId, tick.Native);

        /// <summary>This peer's time per tick in seconds, measured around all its work for a tick. Every state
        /// packet sent from now on carries it; the remote reads it as
        /// <see cref="NetickConnectionStats.RemoteTickSeconds"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetTickSeconds(float seconds) => NetickNative.WorldSetTickSeconds(ValidId, seconds);

        /// <summary>Operational replication memory estimate and live/queued counts.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickMemoryInfo MemoryInfo()
        {
            NetickMemoryInfo info;
            NetickNative.WorldMemoryInfo(ValidId, &info);
            return info;
        }

        /// <summary>How many blocks this world's networked state is held in, and the byte size of each.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int StateBlockCount(out long blockBytes)
        {
            long bytes;
            int  count = NetickNative.WorldStateBlockCount(ValidId, &bytes);
            blockBytes = bytes;
            return count;
        }

        /// <summary>Copies state block <paramref name="index"/> to <paramref name="target"/> when <paramref name="capacity"/> holds it. Returns the
        /// block's byte size, or -1 past the last block. The layout is internal and differs between peers.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long CopyStateBlock(int index, byte* target, long capacity) => NetickNative.WorldCopyStateBlock(ValidId, index, target, capacity);

        /// <inheritdoc cref="CopyStateBlock(int, byte*, long)"/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long CopyStateBlock(int index, Span<byte> target)
        {
            fixed (byte* p = target)
                return NetickNative.WorldCopyStateBlock(ValidId, index, p, target.Length);
        }

        /// <summary>Create an entity this world is the state owner of. Group 0 is global. A prediction key
        /// publishes the identity of this creation to interested peers. Its state may end in
        /// <paramref name="inputOwnerOnlyBytes"/>, which go only to the entity's input owner and to a peer a state-ownership
        /// grant names while it is pending, then <paramref name="stateOwnerOnlyBytes"/>, which go only to that peer, whole,
        /// before it takes state ownership, and ride frame images, so host-migration snapshots. Both are multiples of four
        /// that together fit the state, or the creation fails; like the size, they are fixed for the entity's life.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickEntityId CreateEntity(
            int                       stateBytes,
            int                       type,
            int                       group               = 0,
            NetickSpawnPredictionKey? predictionKey       = null,
            int                       inputOwnerOnlyBytes = 0,
            int                       stateOwnerOnlyBytes = 0)
        {
            if (!predictionKey.HasValue)
                return NetickNative.EntityCreate(ValidId, stateBytes, inputOwnerOnlyBytes, stateOwnerOnlyBytes, type, group, null);
            NetickSpawnPredictionKey key = predictionKey.Value;
            return NetickNative.EntityCreate(ValidId, stateBytes, inputOwnerOnlyBytes, stateOwnerOnlyBytes, type, group, &key);
        }

        /// <summary>Create or find the local speculative entity for one deterministic spawn; it is
        /// confirmed when a matching authoritative birth arrives on <paramref name="server"/>, and fails if that birth has
        /// another type, size or relevancy (see <see cref="CreateEntity"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickEntityId CreatePredictedEntity(
            int                      stateBytes,
            int                      type,
            long                     server,
            Tick                     spawnTick,
            NetickSpawnPredictionKey predictionKey,
            int                      inputOwnerOnlyBytes = 0,
            int                      stateOwnerOnlyBytes = 0)
            => NetickNative.EntityCreatePredicted(ValidId, stateBytes, inputOwnerOnlyBytes, stateOwnerOnlyBytes, type, server, spawnTick.Native, predictionKey);

        /// <summary>Destroy an entity this world is the state owner of, or cancel a pending predicted spawn.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DestroyEntity(NetickEntityId entity)
            => NetickNative.EntityDestroy(ValidId, entity);

        /// <summary>Alive.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsValidEntity(NetickEntityId entity)
            => NetickNative.EntityIsValid(ValidId, entity) != 0;

        /// <summary>Alive, or departing with its final state still readable during event dispatch.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsReadableEntity(NetickEntityId entity)
            => NetickNative.EntityIsReadable(ValidId, entity) != 0;

        /// <summary>Speculative-spawn status, including its final value during rejection callbacks.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsPredictedSpawn(NetickEntityId entity)
            => NetickNative.EntityIsPredictedSpawn(ValidId, entity) != 0;

        /// <summary>Pause an entity's replication, on its state owner, while keeping its identity and storage.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetEnabled(NetickEntityId entity, bool enabled)
            => NetickNative.EntitySetEnabled(ValidId, entity, enabled ? (byte)1 : (byte)0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsEnabled(NetickEntityId entity)
            => NetickNative.EntityIsEnabled(ValidId, entity) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int EntityType(NetickEntityId entity)
            => NetickNative.EntityType(ValidId, entity);

        /// <summary>The entity's network identity; default when the handle names no readable entity.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetId NetId(NetickEntityId entity)
        {
            NetId netId;
            NetickNative.EntityNetId(ValidId, entity, &netId);
            return netId;
        }

        /// <summary>The local handle of a network identity; default when this world has none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickEntityId Find(NetId netId)
            => NetickNative.EntityFind(ValidId, &netId);

        /// <summary>Replicated state capacity in bytes, rounded up to four bytes and fixed for the
        /// identity's lifetime. Four-byte-aligned layouts avoid padding bandwidth.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int StateBytes(NetickEntityId entity)
            => NetickNative.EntityStateBytes(ValidId, entity);

        /// <summary>The state, as <see cref="StatePtr"/>. The state owner writes it and <see cref="Step"/> detects the changes;
        /// a predicting peer may write a proxy and detect it with <see cref="DetectLocalWrites"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<byte> State(NetickEntityId entity)
        {
            IntPtr p = NetickNative.EntityState(ValidId, entity);
            if (p == IntPtr.Zero)
                return Span<byte>.Empty;
            return new Span<byte>(p.ToPointer(), NetickNative.EntityStateBytes(ValidId, entity));
        }

        /// <summary>The state's address, fixed for the entity's life. A departing entity keeps it through its
        /// terminal event until batch end/pop; writes to it then are never synced.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IntPtr StatePtr(NetickEntityId entity) => NetickNative.EntityState(ValidId, entity);

        /// <summary>Where the state sits in the world state: the <see cref="CopyStateBlock(int, Span{byte})"/> block and the byte
        /// offset in it, fixed for the entity's life. False, with -1s, for an entity that is not readable.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StateLocation(NetickEntityId entity, out int block, out long offset)
        {
            int  b;
            long o;
            bool found = NetickNative.EntityStateLocation(ValidId, entity, &b, &o) != 0;
            (block, offset) = (b, o);
            return found;
        }

        /// <summary>Input-owner-only bytes in the entity's state, as every peer receives it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int InputOwnerOnlyBytes(NetickEntityId entity)
            => NetickNative.EntityInputOwnerOnlyBytes(ValidId, entity);

        /// <summary>State-owner-only bytes at the end of the entity's state, as every peer receives it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int StateOwnerOnlyBytes(NetickEntityId entity)
            => NetickNative.EntityStateOwnerOnlyBytes(ValidId, entity);

        /// <summary>Whether this world is the entity's state owner, which authors its state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsStateOwner(NetickEntityId entity)
            => NetickNative.EntityIsStateOwner(ValidId, entity) != 0;

        /// <summary>The peer currently authoring this entity's state. It may differ from
        /// <see cref="Netick.NetId.BirthPeer"/> after a transfer; identity never changes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkPlayerId StateOwner(NetickEntityId entity)
            => NetworkPlayerId.FromNative(NetickNative.EntityStateOwner(ValidId, entity));

        /// <summary>Request to become the state owner of an entity another peer is the state owner of.
        /// Valid for an enabled entity this peer sees and holds received state for. Returns true when a
        /// request is pending; false when it cannot be made, including at MaxEntities (the request
        /// reserves the capacity its takeover needs) and while the state owner's last refusal of this
        /// peer, or a grant whose request lapsed, is still visible. The state owner stops authoring when it grants, and this peer takes
        /// over from its final state. A refused request ends with StateOwnershipRefused; one not taken
        /// over within StateOwnershipRequestTicks, or whose entity is disabled, ends with
        /// StateOwnershipRequestLapsed. Calling again while pending restarts its lifetime.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool RequestStateOwnership(NetickEntityId entity)
            => NetickNative.EntityRequestStateOwnership(ValidId, entity) != 0;

        /// <summary>Grant <paramref name="peer"/>'s pending request on an entity this world is the state
        /// owner of; false when there is no request to answer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool GrantStateOwnership(NetickEntityId entity, NetworkPlayerId peer)
            => NetickNative.EntityGrantStateOwnership(ValidId, entity, peer.Native) != 0;

        /// <summary>Refuse <paramref name="peer"/>'s pending request on an entity this world is the state
        /// owner of; false when there is no request to answer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool RefuseStateOwnership(NetickEntityId entity, NetworkPlayerId peer)
            => NetickNative.EntityRefuseStateOwnership(ValidId, entity, peer.Native) != 0;

        /// <summary>The peer driving this entity's input; Invalid when none.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetworkPlayerId InputOwner(NetickEntityId entity)
            => NetworkPlayerId.FromNative(NetickNative.EntityInputOwner(ValidId, entity));

        /// <summary>Give the entity's input to <paramref name="peer"/>; Invalid clears it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetInputOwner(NetickEntityId entity, NetworkPlayerId peer)
            => NetickNative.EntitySetInputOwner(ValidId, entity, unchecked((int)peer.Native));

        /// <summary>Register what happens to a `type`'s entities when their state owner or input owner
        /// leaves: <paramref name="onStateOwnerLeave"/> (Destroy by default, or TransferToHost for world
        /// objects) and <paramref name="onInputOwnerLeave"/> (Keep by default, or Destroy for player
        /// avatars). Defaults apply to unregistered types.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RegisterLeavePolicy(int type, NetickStateOwnerLeave onStateOwnerLeave, NetickInputOwnerLeave onInputOwnerLeave)
            => NetickNative.WorldRegisterLeavePolicy(ValidId, type, (int)onStateOwnerLeave, (int)onInputOwnerLeave);

        /// <summary>Apply the registered leave policies after a peer departed. Run it on every survivor
        /// that knew the peer; pass <paramref name="adopt"/> = true only on the session host (the host, or
        /// a promoted successor after host loss), which takes over the TransferToHost objects. With
        /// <paramref name="transferAll"/>, passed on every survivor, the departed peer's objects pass to the
        /// session host whatever their state-owner policy: a host that moved rather than left. Its input-owner
        /// policy still applies; with <paramref name="stateOnly"/> it waits for a later call without it.
        /// Connection removal is separate.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ApplyPeerLeave(NetworkPlayerId peer, bool adopt, bool transferAll = false, bool stateOnly = false)
            => NetickNative.WorldApplyPeerLeave(ValidId, peer.Native, (adopt ? PeerLeaveAdopt : 0u) | (transferAll ? PeerLeaveTransferAll : 0u) |
                                                                      (stateOnly ? PeerLeaveStateOnly : 0u));

        private const uint PeerLeaveAdopt = 1, PeerLeaveTransferAll = 2, PeerLeaveStateOnly = 4;

        /// <summary>Release retained data associated with a departed peer when its slot will not be
        /// resumed. Optional housekeeping, separate from the leave policies and connection removal.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PurgePeerNamespace(NetworkPlayerId peer)
            => NetickNative.WorldPurgePeerNamespace(ValidId, peer.Native);

        /// <summary>Declare that a type's state is a run of identical structs <paramref name="strideBytes"/>
        /// apart (an input ring, a history buffer, a fixed array), so updates to it are smaller. A positive
        /// multiple of four; register it identically on every peer before connecting or spawning that type.
        /// <see cref="InputStateStride"/> gives an input ring's stride.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RegisterStateStride(int type, int strideBytes)
            => NetickNative.WorldRegisterStateStride(ValidId, type, strideBytes);

        /// <summary>Allow peers to spawn entities of a type when cfg.AcceptRemoteEntities is off. Limits its
        /// state size and live count per peer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AllowRemoteType(int type, int maxStateBytes, int maxPerPeer)
            => NetickNative.WorldAllowRemoteType(ValidId, type, maxStateBytes, maxPerPeer);

        /// <summary>Turn cfg.AcceptRemoteEntities on or off while the world runs, as a member that takes over as host does.
        /// Turned off, every peer is held to the allowed types from then on, counting what it already has here; nothing
        /// already here is refused. Allow the types first.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetAcceptRemoteEntities(bool accept) => NetickNative.WorldSetAcceptRemoteEntities(ValidId, (byte)(accept ? 1 : 0));

        /// <summary>Pass on to the other connections the entities of a type that another peer is state owner
        /// of, as cfg.Relay does for every type. It does not allow peers to spawn the type. Set it before
        /// such entities exist.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RelayType(int type, bool relay)
            => NetickNative.WorldRelayType(ValidId, type, (byte)(relay ? 1 : 0));

        /// <summary>Per-type override of cfg.StateOwnershipRequests, on worlds that may be the state owner of
        /// this type. Pending requests are answered again under the new policy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetStateOwnershipRequests(int type, NetickStateOwnershipRequests policy)
            => NetickNative.WorldSetStateOwnershipRequests(ValidId, type, (int)policy);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Group(NetickEntityId entity)
            => NetickNative.EntityGroup(ValidId, entity);

        /// <summary>Move an entity, on its state owner, to another interest group. A move is a
        /// delivery-policy change, never a despawn: receivers that lose sight keep a frozen proxy until it
        /// re-enters view or the entity dies.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetGroup(NetickEntityId entity, int group)
            => NetickNative.EntitySetGroup(ValidId, entity, group);

        /// <summary>The entities of a group this world syncs: those it is the state owner of and those it relays, in no
        /// particular order. Fills <paramref name="entities"/> and returns how many there are, which may be more than fit.</summary>
        public int GroupEntities(int group, Span<NetickEntityId> entities)
        {
            fixed (NetickEntityId* p = entities)
                return NetickNative.WorldGroupEntities(ValidId, group, p, entities.Length);
        }

        /// <summary>Set whether a connection receives entities in `group`.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetGroupInterest(long conn, int group, bool interested)
            => NetickNative.ConnectionSetGroupInterest(ValidId, conn, group, interested ? (byte)1 : (byte)0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool GroupInterest(long conn, int group)
            => NetickNative.ConnectionGroupInterest(ValidId, conn, group) != 0;

        /// <summary>Set an entity's delivery divisor for one peer. Requires cfg.SyncDivisors on every peer.
        /// <para><c>0</c> = never sync: the peer's proxy freezes and reports invisible (line of sight,
        /// stealth, fog: narrowphase). <c>1</c> = every tick, the default and the only free one. <c>N</c> =
        /// every Nth tick: still visible, no event, and the receiver interpolates across the sparse stream
        /// on a widened delay.</para>
        /// <para>The shape this is for is distance: 1 near the viewer, coarser outward, 0 past the cull
        /// radius. A sparser rate may transition conservatively so interpolation remains smooth. A denser
        /// rate applies immediately and sheds the extra delay over <c>DivisorCatchupSeconds</c> (50 ms by
        /// default).</para></summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetSyncDivisor(NetickEntityId entity, NetworkPlayerId peer, int divisor)
            => NetickNative.EntitySetSyncDivisor(ValidId, entity, peer.Native, divisor);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int SyncDivisor(NetickEntityId entity, NetworkPlayerId peer)
            => NetickNative.EntitySyncDivisor(ValidId, entity, peer.Native);

        /// <summary>Narrowphase interest is the divisor's {0, 1} case, kept because "can this peer see it"
        /// is how a game asks the question.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetNarrowphaseInterest(NetickEntityId entity, NetworkPlayerId peer, bool interested)
            => NetickNative.EntitySetNarrowphaseInterest(ValidId, entity, peer.Native, interested ? (byte)1 : (byte)0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool NarrowphaseInterest(NetickEntityId entity, NetworkPlayerId peer)
            => NetickNative.EntityNarrowphaseInterest(ValidId, entity, peer.Native) != 0;

        /// <summary>Add one connection to a remote peer. Returns <see cref="InvalidConnection"/> when the
        /// peer already has an active connection or no local slot remains.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long AddConnection(NetworkPlayerId remotePeer)
            => NetickNative.WorldAddConnection(ValidId, remotePeer.Native);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveConnection(long conn)
            => NetickNative.WorldRemoveConnection(ValidId, conn);

        /// <summary>True only while a local connection handle is active.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsValidConnection(long conn)
            => NetickNative.ConnectionIsValid(ValidId, conn) != 0;

        /// <summary>Mark the far end of a connection as a relay hub: the only kind of connection that may
        /// deliver another peer's message, and the route to peers with no direct connection. A message
        /// that names another source on any other connection is refused and the connection flagged.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetRelay(long conn, bool on)
            => NetickNative.ConnectionSetRelay(ValidId, conn, (byte)(on ? 1 : 0));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsRelay(long conn)
            => NetickNative.ConnectionIsRelay(ValidId, conn) != 0;

        /// <summary>Why the core wants this connection dropped; None while healthy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickKickReason KickReason(long conn)
            => (NetickKickReason)NetickNative.ConnectionKickReason(ValidId, conn);

        /// <summary>The next kicked connection at or after <paramref name="cursor"/>. Start the cursor at
        /// zero and call until false: one call per kicked connection, not one per connection.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool NextKick(ref int cursor, out long conn, out NetickKickReason reason)
        {
            conn   = default;
            reason = default;
            fixed (int* c = &cursor)
            fixed (long* k = &conn)
            fixed (NetickKickReason* r = &reason)
                return NetickNative.WorldNextKick(ValidId, c, k, (int*)r) != 0;
        }

        /// <summary>The newest complete remote tick available to gameplay: the rollback anchor for
        /// prediction and the simulation clock's input. Invalid until the first complete update.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Tick ConnectionTick(long conn) => Tick.FromNative(NetickNative.ConnectionTick(ValidId, conn));

        /// <summary>A connection's remote timeline: the received ticks around its play head and the alpha between them,
        /// as a full-rate entity from it is drawn. From and To are null. False before warmup or without a bracket.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryInterpolateConnection(long conn, out NetickInterp interp)
        {
            interp = default;
            fixed (NetickInterp* it = &interp)
                return NetickNative.ConnectionInterpolate(ValidId, conn, it) != 0;
        }

        /// <summary>Connection traffic and loss. Rates are per tick.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickConnectionStats ConnectionStats(long conn)
        {
            NetickConnectionStats s;
            NetickNative.ConnectionStats(ValidId, conn, &s);
            return s;
        }

        /// <summary>Integrate changes and advance the tick, and, when <paramref name="buildPackets"/>,
        /// build one outbound datagram per connection. Pass false on the intermediate ticks of a frame
        /// that runs several and sends once, and true on the last (<see cref="NetickClock.IsLastStep"/>):
        /// build exactly as often as you drain, or reliable fragments strand.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Step(bool buildPackets = true)
        {
            NetickNative.WorldStep(ValidId, (byte)(buildPackets ? 1 : 0));
            ThrowIfFailed();
        }

        /// <summary>Pop a connection's next outbound datagram without copying: the span points into core
        /// memory and is valid only until the next pop or step.</summary>
        public bool PopSend(long conn, out ReadOnlySpan<byte> datagram)
        {
            NetickDatagram dg;
            if (NetickNative.ConnectionPopSend(ValidId, conn, &dg) == 0)
            {
                datagram = default;
                return false;
            }

            datagram = new ReadOnlySpan<byte>(dg.Data.ToPointer(), dg.Length);
            return true;
        }

        /// <summary><see cref="PopSend(long, out ReadOnlySpan{byte})"/> over every connection: the next
        /// datagram and its connection. Start the cursor at zero each send pass and call until false; idle
        /// connections cost nothing.</summary>
        public bool PopSend(ref int cursor, out long conn, out ReadOnlySpan<byte> datagram)
        {
            NetickDatagram dg;
            conn = default;
            bool popped;
            fixed (int* c = &cursor)
            fixed (long* k = &conn)
                popped = NetickNative.WorldPopSend(ValidId, c, k, &dg) != 0;
            if (!popped)
            {
                datagram = default;
                return false;
            }

            datagram = new ReadOnlySpan<byte>(dg.Data.ToPointer(), dg.Length);
            return true;
        }

        /// <summary>Feed one received datagram. <paramref name="arrivalTime"/> is when it arrived, in
        /// seconds on any monotonic scale (only differences are used); pass a negative value (the default)
        /// when you have no timestamp and the arrival-spacing measurement stays silent. Stamp it in the
        /// transport's receive callback: a clock read later samples processing order, not arrival.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Recv(long conn, ReadOnlySpan<byte> data, double arrivalTime = -1.0)
        {
            fixed (byte* p = data)
                NetickNative.ConnectionRecv(ValidId, conn, (IntPtr)p, data.Length, arrivalTime);
            ThrowIfFailed();
        }

        /// <summary>Make every received tick that waits live now. A received complete tick waits, with its events,
        /// for a tick to begin: a <see cref="ClockStep"/> that returns true does this, and a loop without the
        /// clock calls it before simulating a tick; the next <see cref="Step"/> does it at the latest.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReleaseReceived()
        {
            NetickNative.WorldReleaseReceived(ValidId);
            ThrowIfFailed();
        }

        /// <summary>Freeze the current queue, including an empty one. Nested or mixed dispatch is rejected.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickEventBatch BeginEventBatch()
        {
            ThrowIfFailed();
            NetickEventBatch batch;
            if (NetickNative.WorldBeginEventBatch(ValidId, &batch) == 0)
                throw new InvalidOperationException("An event batch or peek is already active.");
            return batch;
        }

        /// <summary>Event <paramref name="index"/> of the batch; false outside it or for a stale batch.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetEvent(in NetickEventBatch batch, int index, out NetickEvent ev)
        {
            NetickEventBatch copy = batch;
            ev = default;
            fixed (NetickEvent* e = &ev)
                return NetickNative.WorldEventAt(ValidId, &copy, index, e) != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool EndEventBatch(ref NetickEventBatch batch)
        {
            fixed (NetickEventBatch* b = &batch)
                return NetickNative.WorldEndEventBatch(ValidId, b) != 0;
        }

        /// <summary>Inspect the next event without consuming it. A despawned or rejected entity's final
        /// state remains readable until <see cref="PopEvent"/>. Do not mix this API with an active event
        /// batch.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool PeekEvent(out NetickEvent ev)
        {
            ev = default;
            fixed (NetickEvent* e = &ev)
                return NetickNative.WorldPeekEvent(ValidId, e) != 0;
        }

        /// <summary>Consume the event returned by <see cref="PeekEvent"/>, releasing any terminal-event
        /// state view.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PopEvent() => NetickNative.WorldPopEvent(ValidId);

        /// <summary>Consume one event immediately. Use <see cref="PeekEvent"/> and <see cref="PopEvent"/>
        /// when a terminal callback needs the entity's final state.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool PollEvent(out NetickEvent ev)
        {
            ev = default;
            fixed (NetickEvent* e = &ev)
                return NetickNative.WorldPollEvent(ValidId, e) != 0;
        }

        /// <summary>The remote source tick of the latest update applied to this entity's live state;
        /// Invalid if it never received one. The authoritative tick a reconcile compares against.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Tick RecvTick(NetickEntityId entity)
            => Tick.FromNative(NetickNative.EntityRecvTick(ValidId, entity));

        /// <summary>Whether a received entity was already there when this peer started receiving from its
        /// source: it came with that source's first complete tick, or with a host-migration baseline. False
        /// for an entity this world is the state owner of, and for one that arrived later.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ArrivedInFirstTick(NetickEntityId entity)
            => NetickNative.EntityArrivedInFirstTick(ValidId, entity) != 0;

        /// <summary>Drain the entities whose live state received new remote data since the last drain,
        /// deduplicated and despawn-safe. Loop until false; after feeding all datagrams, poll this to build
        /// the reconcile set instead of scanning every predicted entity.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool PollRecvEntity(out NetickEntityId entity)
        {
            entity = default;
            fixed (NetickEntityId* e = &entity)
                return NetickNative.WorldPollRecvEntity(ValidId, e) != 0;
        }

        /// <summary>The newest authoritative payload, read without restoring it, as a span over core
        /// memory with the same base and length as <see cref="State"/>, so the integration can compare its
        /// prediction on its own tolerance. <paramref name="tick"/> is the tick that state is from. Empty
        /// before the first authoritative update; valid until the next receive or step.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> RemoteState(NetickEntityId entity, out Tick tick)
        {
            uint   native = Tick.Invalid.Native;
            IntPtr p      = NetickNative.EntityRemoteState(ValidId, entity, &native);
            tick = Tick.FromNative(native);
            if (p == IntPtr.Zero)
                return ReadOnlySpan<byte>.Empty;
            return new ReadOnlySpan<byte>(p.ToPointer(), NetickNative.EntityStateBytes(ValidId, entity));
        }

        /// <summary>Restore a proxy's live payload to the newest authoritative state, discarding local
        /// prediction writes. Needs cfg.RetainRemoteState; not for an entity this world is the state owner
        /// of; a no-op before the first authoritative update.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RestoreRemote(NetickEntityId entity)
            => NetickNative.EntityRestoreRemote(ValidId, entity);

        /// <summary>Detect proxy payloads changed by prediction since their newest authoritative state.
        /// Call once after prediction jobs join; <see cref="Step"/> detects the state owner's own changes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DetectLocalWrites() => NetickNative.WorldDetectLocalWrites(ValidId);

        /// <summary>Revert every proxy this peer wrote to the newest payload its source sent, and empty the
        /// set. Call before each prediction resimulation: what the last one wrote is what this one must
        /// start without. Needs cfg.RetainRemoteState.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RevertLocalWrites() => NetickNative.WorldRevertLocalWrites(ValidId);

        /// <summary>Drain the same set one entity at a time (loop until false) instead of reverting it
        /// wholesale, for instance to skip restoring an entity whose prediction was right.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool PollLocalWrite(out NetickEntityId entity)
        {
            entity = default;
            fixed (NetickEntityId* e = &entity)
                return NetickNative.WorldPollLocalWrite(ValidId, e) != 0;
        }

        /// <summary>Empty the set without reverting. Exactly one consumer must empty it each frame: a
        /// predicting peer lets <see cref="RevertLocalWrites"/> do it, or calls this in a frame that keeps
        /// what it predicted; a peer that never predicts calls this.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClearLocalWrites() => NetickNative.WorldClearLocalWrites(ValidId);

        /// <summary>Walk the locally written entities without consuming them; start the cursor at zero.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool NextLocalWrite(ref int cursor, out NetickEntityId entity)
        {
            entity = default;
            fixed (int* c = &cursor)
            fixed (NetickEntityId* e = &entity)
                return NetickNative.WorldNextLocalWrite(ValidId, c, e) != 0;
        }

        /// <summary>Create this peer's input ring entity: `rowBytes` bytes per player per tick,
        /// `localPlayers` copies (several players on one machine), and `ringTicks` retained ticks. Size the retention for tick
        /// rate, RTT, jitter, and prediction lead.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickEntityId CreateInput(int rowBytes, int localPlayers, int ringTicks, int type, int group)
            => NetickNative.InputCreate(ValidId, rowBytes, localPlayers, ringTicks, type, group);

        /// <summary>The state stride of an input ring with these rows, to pass to
        /// <see cref="RegisterStateStride"/> for its type; 0 for arguments <see cref="CreateInput"/> refuses.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int InputStateStride(int rowBytes, int localPlayers)
        {
            EnsureVersion();
            return NetickNative.InputStateStride(rowBytes, localPlayers);
        }

        /// <summary>Stage the full row (localPlayers × rowBytes bytes) for `targetTick`. Skipped when equal
        /// to the newest row, so a held input costs no wire bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteInput(NetickEntityId entity, Tick targetTick, ReadOnlySpan<byte> row)
        {
            fixed (byte* p = row)
                NetickNative.InputWrite(ValidId, entity, targetTick.Native, (IntPtr)p);
        }

        /// <summary>The newest input row at or before `tick` for `playerIndex`: `row` is that player's
        /// subrow (`rowBytes` long, the value passed to CreateInput) in core memory, valid until the next
        /// receive or write; `duplicated` marks a held input. False when nothing at or before `tick` is
        /// buffered, or when the ring's rows are shorter than `rowBytes`. Works on the state owner and on
        /// proxies.</summary>
        public bool TryFetchInput(NetickEntityId entity, Tick tick, int playerIndex, int rowBytes, out ReadOnlySpan<byte> row, out bool duplicated)
            => TryFetchInput(entity, tick, playerIndex, rowBytes, 0, out row, out duplicated);

        internal bool TryFetchInput(NetickEntityId entity, Tick tick, int playerIndex, int rowBytes, int ringRowBytes, out ReadOnlySpan<byte> row, out bool duplicated)
        {
            IntPtr p;
            byte   held;
            bool   fetched = NetickNative.InputFetch(ValidId, entity, tick.Native, playerIndex, &p, &held) != 0;
            duplicated = held != 0;
            if (!fetched || p == IntPtr.Zero || rowBytes < 0)
            {
                row = default;
                return false;
            }

            if (ringRowBytes <= 0)
                ringRowBytes = InputRowBytes(entity);
            if (rowBytes > ((ringRowBytes + 3) & ~3))
            {
                row = default;
                return false;
            }

            row = new ReadOnlySpan<byte>(p.ToPointer(), rowBytes);
            return true;
        }

        /// <summary>Bytes in one player's row of this input ring as its creator declared them; 0 when the
        /// entity is not an input ring or its header has not arrived.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int InputRowBytes(NetickEntityId entity) => NetickNative.InputRowBytes(ValidId, entity);

        /// <summary>Accumulate one frame of real time into the simulation clock and run its control loop
        /// against <paramref name="pacer"/>: it holds the local simulation ahead of that connection by
        /// about RTT plus a margin, so a predicted input lands just before the tick it targets. A
        /// predicting client passes its server connection; a peer that simulates authoritatively passes
        /// <see cref="InvalidConnection"/> to free-run at the nominal rate. Either way it banks whole ticks,
        /// drained with <see cref="ClockStep"/>, and the sub-tick alpha. Once per frame.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClockAdvance(long pacer, float deltaSeconds)
            => NetickNative.WorldClockAdvance(ValidId, pacer, deltaSeconds);

        /// <summary>Consume one banked tick; false when the frame is drained. Drive the fixed step as
        /// `while (ClockStep()) { ... }`; the core never calls back into the simulation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ClockStep() => NetickNative.WorldClockStep(ValidId) != 0;

        /// <summary>The clock's pacing: which tick to predict to and the sub-tick alpha. False until the
        /// clock has a target to lock onto. Advisory: it never moves this world's own tick.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetClock(out NetickClock clock)
        {
            clock = default;
            fixed (NetickClock* c = &clock)
                return NetickNative.WorldClock(ValidId, c) != 0;
        }

        /// <summary>Bracket the integer <paramref name="targetTick"/> on an entity's timeline: the two
        /// snapshots and their ticks. False when it cannot bracket (fall back to live). The caller derives
        /// alpha from its fractional target and does the typed interpolation.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TrySample(NetickEntityId entity, Tick targetTick, out NetickInterp interp, NetickInterpSource source = NetickInterpSource.Auto)
        {
            interp = default;
            fixed (NetickInterp* it = &interp)
                return NetickNative.EntitySample(ValidId, entity, (int)source, targetTick.Native, it) != 0;
        }

        /// <summary>Advance remote playback by one rendered frame's delta seconds; the per-connection
        /// anti-jitter play heads run off it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RenderAdvance(float deltaSeconds)
            => NetickNative.WorldRenderAdvance(ValidId, deltaSeconds);

        /// <summary>Snapshot live as local interpolation's From endpoint; To is live itself at render. Call
        /// it just before the authoring writes of the frame's final tick: after draining the step whose
        /// <see cref="NetickClock.IsLastStep"/> is set, before that tick's game logic. A predicting client
        /// authors in its reconcile resimulation, so it captures there, before the final resimulated tick.
        /// <para>Not calling it is a supported mode: local interpolation then reports no bracket and you
        /// render live, with no interpolation and no added latency. One full-state copy per frame.</para></summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void CaptureLocalFrom() => NetickNative.WorldCaptureLocalFrom(ValidId);

        /// <summary>Interpolate an entity at the current play head: the two bracketing snapshots and the
        /// core's anti-jitter alpha. False until warmed up or unable to bracket (fall back to live).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryInterpolate(NetickEntityId entity, out NetickInterp interp, NetickInterpSource source = NetickInterpSource.Auto)
        {
            interp = default;
            fixed (NetickInterp* it = &interp)
                return NetickNative.EntityInterpolate(ValidId, entity, (int)source, it) != 0;
        }

        /// <summary>Integer position of the remote play head on this entity's timeline; Invalid when it
        /// has none (state owner, no source connection, clock not warmed up). It is the floor of the
        /// sub-tick head: playback has reached data tick T when <c>RenderTick + 1 &gt;= T</c>. Pair with
        /// <see cref="RecvTick"/> for T.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Tick RenderTick(NetickEntityId entity)
            => Tick.FromNative(NetickNative.EntityRenderTick(ValidId, entity));

        /// <summary>The From snapshot bytes of a sample.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> InterpFrom(in NetickInterp it, int bytes)
            => new ReadOnlySpan<byte>(it.From.ToPointer(), bytes);

        /// <summary>The To snapshot bytes of a sample.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> InterpTo(in NetickInterp it, int bytes)
            => new ReadOnlySpan<byte>(it.To.ToPointer(), bytes);

        /// <summary>Send a reliable-ordered message on a connection, on <paramref name="channel"/> (a
        /// lower index has priority). Returns local acceptance; keep and retry the payload on WouldBlock.
        /// A nonzero <paramref name="token"/> is reported back by <see cref="PollDelivered"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickSendResult SendReliable(long conn, uint target, ReadOnlySpan<byte> data, int channel = 0, ulong token = 0)
            => SendMessage(conn, target, NetickDelivery.Reliable, data, channel, token);

        /// <summary>Send a reliable or unreliable message on a connection. <paramref name="target"/> is the
        /// logical destination for a reliable message; use the connection's remote peer for direct
        /// unreliable delivery.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickSendResult SendMessage(long conn, uint target, NetickDelivery delivery, ReadOnlySpan<byte> data, int channel = 0, ulong token = 0)
        {
            fixed (byte* p = data)
                return (NetickSendResult)NetickNative.ConnectionSendMsg(ValidId, conn, target, (int)delivery, channel, (IntPtr)p, data.Length, token);
        }

        /// <summary>Entity-relative multicast: send reliably to the entity's state owner, input owner,
        /// proxies, everyone, or the replay only. Pass a default entity for Everyone or Replay.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NetickSendReport SendReliable(NetickMessagePeers peers, NetickEntityId entity, ReadOnlySpan<byte> data, int channel = 0, ulong token = 0)
        {
            NetickSendReport report;
            fixed (byte* p = data)
                NetickNative.WorldSendMsg(ValidId, (int)peers, entity, (int)NetickDelivery.Reliable, channel, (IntPtr)p, data.Length, token, &report);
            return report;
        }

        /// <summary>Record broadcast and replay-only messages into subsequent encoded frames.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetReplayRecording(bool on) => NetickNative.WorldSetReplayRecording(ValidId, (byte)(on ? 1 : 0));

        /// <summary>A connection's next message, without copying: the span points into core memory,
        /// starts 8-byte aligned, and is valid only until the next receive or poll.</summary>
        public bool PollMessage(long conn, out ReadOnlySpan<byte> data)
        {
            NetickMessage m;
            if (NetickNative.ConnectionPollMsg(ValidId, conn, &m) == 0)
            {
                data = default;
                return false;
            }

            data = new ReadOnlySpan<byte>(m.Data.ToPointer(), m.Length);
            return true;
        }

        /// <summary><see cref="PollMessage(long, out ReadOnlySpan{byte})"/> with the peer that sent it and
        /// whether it came reliably. The core vouches for `source`: it is the connection's own peer unless
        /// the connection is a relay's.</summary>
        public bool PollMessage(long conn, out ReadOnlySpan<byte> data, out uint source, out bool reliable)
        {
            NetickMessage m;
            if (NetickNative.ConnectionPollMsg(ValidId, conn, &m) == 0)
            {
                data     = default;
                source   = 0;
                reliable = false;
                return false;
            }

            data     = new ReadOnlySpan<byte>(m.Data.ToPointer(), m.Length);
            source   = m.Source;
            reliable = m.Delivery == NetickDelivery.Reliable;
            return true;
        }

        /// <summary><see cref="PollMessage(long, out ReadOnlySpan{byte}, out uint, out bool)"/> over every
        /// connection, the way <see cref="PopSend(ref int, out long, out ReadOnlySpan{byte})"/> walks them.
        /// Each connection's messages keep their order.</summary>
        public bool PollMessage(ref int cursor, out long conn, out ReadOnlySpan<byte> data, out uint source, out bool reliable)
        {
            NetickMessage m;
            conn = default;
            bool polled;
            fixed (int* c = &cursor)
            fixed (long* k = &conn)
                polled = NetickNative.WorldPollMsg(ValidId, c, k, &m) != 0;
            if (!polled)
            {
                data     = default;
                source   = 0;
                reliable = false;
                return false;
            }

            data     = new ReadOnlySpan<byte>(m.Data.ToPointer(), m.Length);
            source   = m.Source;
            reliable = m.Delivery == NetickDelivery.Reliable;
            return true;
        }

        /// <summary>The token of the next confirmed reliable message.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool PollDelivered(long conn, out ulong token)
        {
            token = default;
            fixed (ulong* t = &token)
                return NetickNative.ConnectionPollDelivered(ValidId, conn, t) != 0;
        }

        /// <summary>Reliable channel occupancy and shared unreliable queue pressure.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetQueueInfo(long conn, int channel, out NetickQueueInfo info)
        {
            info = default;
            fixed (NetickQueueInfo* i = &info)
                return NetickNative.ConnectionQueueInfo(ValidId, conn, channel, i) != 0;
        }

        /// <summary>Game data recorded with this world's frames: bytes you own, carried beside the entities
        /// by every later capture or recording until replaced. Empty clears it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetFrameUserData(ReadOnlySpan<byte> data)
        {
            fixed (byte* p = data)
                NetickNative.FrameSetUserData(ValidId, (IntPtr)p, data.Length);
        }

        /// <summary>The game data of the frame most recently applied to this world (a seek, a replay frame,
        /// or a migration snapshot); empty when it carried none. Valid until the next one.</summary>
        public ReadOnlySpan<byte> FrameUserData
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                int    bytes;
                IntPtr p = NetickNative.FrameUserData(ValidId, &bytes);
                return p == IntPtr.Zero ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(p.ToPointer(), bytes);
            }
        }
    }
}
