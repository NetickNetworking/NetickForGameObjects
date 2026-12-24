using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Serialization;

namespace Netick.Unity
{
    /// <summary>A project's network settings as an asset: what a sandbox starts with, edited in the inspector instead
    /// of written in code. A sandbox works on a copy it makes as it starts, so one asset starts any number of them. The
    /// settings a session shares come from its server: a client takes them when it connects.</summary>
    [CreateAssetMenu(fileName = "NetickConfig", menuName = "Netick/Config", order = 0)]
    public sealed class NetickConfig : ScriptableObject
    {
        // Serialized settings fields, grouped in sections by NetickConfigEditor.

        [Tooltip("Registered prefabs: every peer must list the same ones in the same order.")]
        public List<NetworkObject> Prefabs        = new();
        [Tooltip("Keep the prefab list current automatically: every prefab under the folders below with a NetworkObject at its root, " +
                 "in an order every machine agrees on. Off, you edit the list yourself.")]
        public bool                AutoGetPrefabs = true;
        [Tooltip("Folders searched for network prefabs.")]
        public string[]            PrefabFolders  = { "Assets" };

        [Tooltip("Network simulation rate, in ticks per second. Sets Time.fixedDeltaTime while Netick steps physics (restored on shutdown). A client takes it from its server. Default: 60")]
        [Range(2, 256)] public int       TickRate           = 60;
        [Tooltip("The most time one frame catches up on when the frame rate is low, in seconds: it runs at most this long's worth of " +
                 "ticks, and at least one. After a longer hitch the rest are dropped, not caught up. Default: 0.2")]
        [Range(0.001f, 1f)] public float MaxAllowedTimestep = 0.2f;

        [Tooltip("Maximum players the session can hold (on a host, this includes the host itself; on a dedicated server, the maximum connected clients). At most 2048. A client takes it from its server. Default: 64")]
        [FormerlySerializedAs("MaxConnections")]
        [Min(1)] public int    MaxPlayers                  = 64;
        [Tooltip("Network objects alive at once, across all peers. At most 16777216. A client takes it from its server. Default: 1024")]
        [Min(1)] public int    MaxObjects                  = 1024;
        [Tooltip("Largest datagram, in bytes. Keep it under the smallest path MTU you expect. At most 65507, the largest UDP payload. A client takes it from its server. Default: 1000")]
        [Min(64)] public int   MaxDatagramBytes            = 1000;
        [Tooltip("Maximum bytes of state one tick may send to a peer, split across Max Datagram Bytes datagrams. State that does not fit " +
                 "waits for the next tick. At most 1048576 (1 MB). A client takes it from its server. Default: 16384")]
        [FormerlySerializedAs("MaxSendableDataSize")]
        [Min(64)] public int   MaxStateBytesPerTick        = 16384;
        [Tooltip("Largest reliable message or SendData call, in bytes, including a small framing header. At most 1048576 (1 MB). A client takes it from its server. Default: 4096")]
        [Min(64)] public int   MaxReliableMessageBytes     = 4096;
        [Tooltip("Bytes each reliable channel of a connection may hold until acknowledged, and on receive until polled. Always raised to fit the largest message. At most 67108864 (64 MB). Default: 262144")]
        [Min(4096)] public int ReliableBufferBytes         = 262144;
        [Tooltip("Maximum fragments of reliable traffic one tick may send to a peer. Raise for faster bulk transfers. At most 256. A client takes it from its server. Default: 8")]
        [Min(1)] public int    MaxReliableFragmentsPerTick = 8;
        [Tooltip("Allow an oversized state backlog to spill onto the ordered reliable stream so severe congestion still makes progress. Default: off")]
        public bool            ReliableStateOverflow;
        [Tooltip("Bytes of networked state memory allocated at a time. One object's state must fit in one block, so raise it for objects " +
                 "with very large state. At most 67108864 (64 MB). A client takes it from its server. Default: 131072")]
        [FormerlySerializedAs("AllocatorStateBlockSize")]
        [Min(4096)] public int StateAllocatorBlockSize     = 131072;
        [Tooltip("Bytes of Netick's bookkeeping memory allocated at a time. At most 67108864 (64 MB). Default: 524288")]
        [FormerlySerializedAs("AllocatorMetaBlockSize")]
        [Min(4096)] public int MetaAllocatorBlockSize      = 524288;

        internal const int MaxPlayersCap = 2048, MaxObjectsCap = 1 << 24, MaxDatagramBytesCap = 65507,
                           MaxStateBytesPerTickCap = 1 << 20, MaxReliableMessageBytesCap = 1 << 20, ReliableBufferBytesCap = 1 << 26,
                           MaxReliableFragmentsPerTickCap = 256, AllocatorBlockCap = 1 << 26;

        [Tooltip("Clients run the objects they provide input for ahead of the server and are corrected. Default: on")]
        public bool               Predict     = true;
        [Tooltip("Clients: the most ticks one predicts ahead of its server's state; further ahead, it shows that state until it is back within. " +
                 "0 is a second's worth at the session's tick rate. Default: 0")]
        [Min(0)] public int       MaxPredictedTicks;
        [Tooltip("A server or peer syncs state every this many ticks: less bandwidth, more latency. Clients send their input every tick. A client takes it from its server. Default: 1")]
        [FormerlySerializedAs("ServerDivisor"), FormerlySerializedAs("SendDivisor")]
        [Range(1, 10)] public int SyncDivisor = 1;

        [Tooltip("Predicting clients step physics for the ticks they run again, so predicted rigidbodies respond at once. Costs a physics step " +
                 "per such tick, so keep it off without predicted rigidbodies. Default: off")]
        [FormerlySerializedAs("PredictedClientPhysics")]
        public bool        PhysicsPrediction;
        [Tooltip("The physics engine each sandbox steps once per tick: 3D (Rigidbody), 2D (Rigidbody2D), or None, which steps nothing. Default: 3D")]
        public PhysicsType PhysicsType = PhysicsType.Physics3D;

        [Tooltip("Run NetworkRender and interpolation in a headless build. Change callbacks run either way. Default: off")]
        public bool                     InvokeRenderInHeadless;
        [Tooltip("Where NetworkRender runs: before the game's Updates, or after them and before its LateUpdates. Default: LateUpdate")]
        public NetworkRenderInvokeOrder RenderInvokeOrder = NetworkRenderInvokeOrder.LateUpdate;

        [Tooltip("Additive scenes the session host can keep loaded at once. A client takes it from its server. Default: 4")]
        [Range(0, 64)] public int MaxAdditiveScenes = 4;

        [Tooltip("Host-client: milliseconds between sampling input and the tick it takes effect, on every member. The server, and clients when " +
                 "Forward Input is on, then hold a player's input before they simulate its tick. Default: 0")]
        [Range(0, 500)] public int InputDelayMilliseconds;
        [Tooltip("Host-client: the server sends every player's input to every client, so a client can read the input of objects other players drive. A client takes it from its server. Default: off")]
        public bool                ForwardInput;
        [Tooltip("Players each peer sends input for (split screen). Default: 1")]
        [Range(1, 8)] public int   LocalPlayers = 1;

        [Tooltip("Seconds added to the remote interpolation delay, for a steadier picture over a poor connection. Default: 0")]
        [Range(0f, 1f)] public float ExtraInterpolationDelay;
        [Tooltip("Seconds the remote interpolation delay may reach, Extra Interpolation Delay included: less delay, choppier playback when " +
                 "arrivals vary more. Never below the time between arrivals. 0 for no limit. Default: 0")]
        [Range(0f, 2f)] public float MaxInterpolationDelay;

        [Tooltip("Log when a sandbox starts and stops, peers connect and leave, recordings and replays start and stop, " +
                 "and the host migrates. Warnings and errors are logged either way. Default: on")]
        public bool EnableLogging = true;

        [Tooltip("Time what each part of a sandbox's frame takes, for its Monitor, and show each behaviour type's callbacks in the Unity Profiler. " +
                 "It costs a little in every frame: turn it off for a release. Default: off")]
        public bool EnableProfiling;

        [Tooltip("Spread the work of preparing what each tick syncs over Unity's job threads. It pays off on a server with many clients " +
                 "or many changing objects. Default: off")]
        public bool EnableMultithreading;
        [Tooltip("Call NetworkDestroy on every network object when a sandbox shuts down. Default: off")]
        public bool InvokeDestroyOnShutdown;
        [Tooltip("Call NetworkUpdate every frame. Turn it off to save the calls when no behaviour needs them. Default: on")]
        public bool InvokeUpdate = true;
        [Tooltip("Network the behaviours and event listeners on inactive children of network objects. Off, they are left out " +
                 "as the prefab or scene has them. Default: off")]
        public bool IncludeInactiveObjects;

        [Tooltip("Servers and hosts refuse objects and state authored by clients, except their input, and so does a client that takes over as host. " +
                 "Off, clients may own objects and the server takes their state. A client takes it from its server. Default: on")]
        public bool Authoritative = true;

        [Tooltip("Cut the world into cells, and sync to each peer the objects with the AreaOfInterest filter only in the cells its areas overlap. " +
                 "Custom interest groups and Per Peer Rates work with it off. A client takes it, and the interest settings below, from its server. Default: off")]
        [FormerlySerializedAs("EnableInterestManagement")]
        public bool               EnableAreaOfInterest;
        [Tooltip("The custom interest groups, numbered from 0, for objects with the Custom filter. They work with Area Of Interest off. Default: 0")]
        [FormerlySerializedAs("CustomGroupCount")]
        [Min(0)] public int       CustomInterestGroupCount;
        [Tooltip("One grid per entry, a layer. The size of a cell on each axis; 0 ignores that axis, so (100, 0, 100) is a flat grid over X and Z.")]
        public Vector3[]          AoICellSizes = { new Vector3(100f, 0f, 100f) };
        [Tooltip("The size of the playable space, centred on the origin. Every cell in it has an interest group of its own, so a peer gets " +
                 "exactly the cells its areas overlap. Cells outside it share those groups, so a peer may get what it did not need. " +
                 "Every cell costs memory for every peer.")]
        [FormerlySerializedAs("WorldSize")]
        public Vector3            AoIWorldSize = new(1600f, 0f, 1600f);
        [Tooltip("Allow syncing an object to one peer less often, or not at all: NetworkObject.SetInterest and SetSyncDivisor. " +
                 "Full Rate Distance turns it on by itself. Default: off")]
        [FormerlySerializedAs("EnableNarrowphaseFiltering")]
        public bool               PerPeerRates;
        [Tooltip("AreaOfInterest objects farther than this from all of a peer's areas sync to it less often: every 2nd tick " +
                 "up to twice this distance, every 4th up to four times, and so on. 0 = always every tick. Default: 0")]
        [Min(0f)] public float    FullRateDistance;
        [Tooltip("The slowest rate distance can give: every Nth tick. Default: 8")]
        [Range(1, 64)] public int MaxDivisor   = 8;

        // Lag compensation: drawn by the lag compensation package's inspector section.
        [Tooltip("Host-client: every player's input carries the moment it was looking at, so a server can rewind its queries to what that " +
                 "player saw. Off, nothing extra is synced. A client takes it, and the settings below, from its server. Default: off")]
        public bool                  EnableLagCompensation;
        [Tooltip("The furthest back, in seconds, a server rewinds for a player; a player further behind is rewound this far. Default: 0.5")]
        [Range(0f, 1f)] public float MaxRewindTime                 = 0.5f;
        [Tooltip("How many synced ticks each coarse bound of the queries covers. More tolerates more lost ticks in a row, with looser bounds. Default: 3")]
        [Range(2, 10)] public int    SnapshotPairsToCover          = 3;
        [Tooltip("The step the rewind alpha is sent in, so a client and its server rewind to the same moment. -1 sends it exact. Default: 0.001")]
        [Min(-1f)] public float      LagCompensationAlphaPrecision = 0.001f;

        [Tooltip("Draw rigidbodies that are not networked between their physics steps. Default: on")]
        public bool InterpolateLocalRigidbodies = true;

        [Tooltip("Record each sandbox started from these settings to a new file in Network.ReplaysFolder, from the moment it has its peer id. Default: off")]
        public bool                      ReplayRecordOnStartup;
        [Tooltip("Compress the files sandboxes record (Recorder.CompressFile). They play back the same, from smaller files. Default: off")]
        public bool                      ReplayFileCompression;
        [Tooltip("Seconds between the self-contained frames a recording stores (Recorder.KeyframeInterval). Shorter makes seeking " +
                 "cheaper and recordings larger. Default: 1")]
        [Range(0.01f, 60f)] public float ReplayKeyframeInterval = 1f;

        [Tooltip("Any member can take over as host when the host leaves (NetworkSandbox.MigrateHost). A client takes it from its server. Default: off")]
        public bool                    HostMigration;
        [Tooltip("Seconds between the snapshots a host sends so its successor can recover objects it never received. 0 sends none. A client takes it from its server. Default: 1")]
        [Range(0f, 10f)] public float  MigrationSnapshotSeconds  = 1f;
        [Tooltip("Host-client: seconds a new host waits for the members to reconnect to it. One that has not by then left with the old host. " +
                 "0 waits for ever. A client takes it from its server. Default: 10")]
        [Range(0f, 120f)] public float MigrationReconnectSeconds = 10f;
        [Tooltip("Host-client: seconds a client that lost its host waits to reach a new one. After that it leaves the session " +
                 "(OnDisconnectedFromServer). 0 waits for ever. A client takes it from its server. Default: 20")]
        [Range(0f, 120f)] public float MigrationWaitSeconds      = 20f;

        [Tooltip("Client: times it dials its server again after losing it, not after leaving or being kicked. " +
                 "0 does not. Default: 0")]
        [Range(0, 10)] public int     ReconnectAttempts;
        [Tooltip("Seconds before the first of those attempts; each next waits twice as long, up to 30. Default: 1")]
        [Range(0f, 30f)] public float ReconnectDelaySeconds = 1f;

        [Tooltip("The game's version: peers of different versions are refused when they connect. Empty uses the application version.")]
        public string GameVersion;

        /// <summary>Behaviour types whose number Project Settings &gt; Script Execution Order changes, kept by the
        /// editor in every settings asset (ExecutionOrderBaker), since builds cannot read that window.</summary>
        [Serializable]
        internal struct TypeOrder
        {
            public string Type;
            public int    Order;
        }

        [SerializeField, HideInInspector] internal List<TypeOrder> TypeOrders = new();

        private void OnEnable()
        {
            if (TypeOrders is { Count: > 0 })
                ExecutionOrders.Use(TypeOrders);
        }

        /// <summary>Name of the project's settings asset in a Resources folder.</summary>
        public const string ResourceName = "netickConfig";

        private static NetickConfig _default;

        /// <summary>The project's settings (Tools > Netick > Settings): the asset named <see cref="ResourceName"/>
        /// in a Resources folder, or null. A start given no settings uses it.</summary>
        public static NetickConfig Default
        {
            get => _default != null ? _default : _default = Resources.Load<NetickConfig>(ResourceName);
            internal set => _default = value;
        }

        /// <summary>The game's version these settings give: <see cref="GameVersion"/>, else the application's.</summary>
        internal string VersionOrApplication => string.IsNullOrEmpty(GameVersion) ? Application.version : GameVersion;

        internal bool UsesPerPeerRates
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => PerPeerRates || FullRateDistance > 0f;
        }

        internal InterestGrid MakeInterestGrid() => new(EnableAreaOfInterest, AoICellSizes, AoIWorldSize, CustomInterestGroupCount);

        /// <summary>A sandbox's own copy of <paramref name="source"/>, or of the defaults when it is null.</summary>
        internal static NetickConfig CopyOf(NetickConfig source)
        {
            NetickConfig c = source != null ? Instantiate(source) : CreateInstance<NetickConfig>();
            c.hideFlags      = HideFlags.DontSave;
            c.name           = "Sandbox Settings";
            c.AutoGetPrefabs = false;
            return c;
        }

        /// <summary>Core connection capacity for <paramref name="mode"/> derived from <see cref="MaxPlayers"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int CoreMaxConnections(NetworkStartMode mode) => mode switch
        {
            NetworkStartMode.Server => Math.Max(1, MaxPlayers),
            NetworkStartMode.Client when !HostMigration => 1,
            NetworkStartMode.SinglePlayer or NetworkStartMode.Replay => 1,
            _ => Math.Max(1, MaxPlayers - 1),
        };

        /// <summary>The core's settings for a sandbox of <paramref name="mode"/>. <paramref name="localPeer"/> is a client's or peer's
        /// id, and a migratable host's; an Invalid one is 0.</summary>
        internal NetickConfigData CoreConfig(NetworkStartMode mode, NetworkPlayerId localPeer)
        {
            // Any member of a migratable session may end up the host: each relays and has its own id. A client accepts every member's
            // objects until it takes over as host, when an authoritative session's new host turns its gate on (NetworkSandbox.Migrate).
            // A server passes clients' objects on to the other clients: all of them, or with Authoritative on, those of types a client may take over.
            (NetworkPlayerId peer, bool accept, bool relay) = mode switch
            {
                NetworkStartMode.Host when HostMigration => (localPeer, !Authoritative, true),
                NetworkStartMode.Client when HostMigration => (localPeer, true, true),
                NetworkStartMode.Server or NetworkStartMode.Host => (default, !Authoritative, !Authoritative),
                NetworkStartMode.SinglePlayer => (default, false, false),
                NetworkStartMode.Replay => (default, true, false),
                _ => (localPeer, true, false),
            };
            NetickConfigData c = NetickWorld.DefaultConfig();
            c.LocalPeer                   = peer.IsValid ? peer.Native : 0;
            c.AcceptRemoteEntities        = accept;
            c.Relay                       = relay;
            c.Interpolation               = true;
            c.TickRate                    = TickRate;
            c.MaxPeers                    = Math.Max(1, MaxPlayers) + 1;
            c.MaxConnections              = CoreMaxConnections(mode);
            c.MaxEntities                 = MaxObjects;
            c.MtuBytes                    = MaxDatagramBytes;
            c.MaxStateBytesPerTick        = MaxStateBytesPerTick;
            c.ReliableMaxMsgBytes         = MaxReliableMessageBytes;
            c.ReliableBufferBytes         = ReliableBufferBytes;
            c.MaxReliableFragmentsPerTick = MaxReliableFragmentsPerTick;
            c.ReliableStateOverflow       = ReliableStateOverflow;
            c.StateBlockBytes             = (UIntPtr)StateAllocatorBlockSize;
            c.MetaBlockBytes              = (UIntPtr)MetaAllocatorBlockSize;
            c.ExtraInterpolationDelay     = ExtraInterpolationDelay;
            c.MaxInterpolationDelay       = MaxInterpolationDelay;
            return c;
        }

        /// <summary>Take the core settings a session shares, as a client that joined runs with them.</summary>
        internal void TakeCore(in NetickConfigData core)
        {
            TickRate                    = core.TickRate > 0 ? core.TickRate : 60;
            MaxPlayers                  = Math.Max(1, core.MaxPeers - 1);
            MaxObjects                  = core.MaxEntities;
            MaxDatagramBytes            = core.MtuBytes;
            MaxStateBytesPerTick        = core.MaxStateBytesPerTick > 0 ? core.MaxStateBytesPerTick : core.MtuBytes;
            MaxReliableMessageBytes     = core.ReliableMaxMsgBytes > 0 ? core.ReliableMaxMsgBytes : 4096;
            MaxReliableFragmentsPerTick = core.MaxReliableFragmentsPerTick > 0 ? core.MaxReliableFragmentsPerTick : 8;
            StateAllocatorBlockSize     = (int)core.StateBlockBytes;
        }

        /// <summary>Problems with these settings, for the inspector and for a start that would fail.</summary>
        public void Validate(List<string> problems)
        {
            var seen = new HashSet<NetworkObject>();
            for (int i = 0; i < Prefabs.Count; i++)
                if (Prefabs[i] == null)
                    problems.Add($"Prefab {i} is empty.");
                else if (!seen.Add(Prefabs[i]))
                    problems.Add($"Prefab '{Prefabs[i].name}' is listed twice.");
                else if (Prefabs[i].transform.parent != null)
                    problems.Add($"'{Prefabs[i].name}' is nested in '{Prefabs[i].transform.root.name}': list the prefab's root, which spawns it.");
            if (PhysicsPrediction && !Predict)
                problems.Add("Physics Prediction has no effect without Predict.");
            if (PhysicsPrediction && PhysicsType == PhysicsType.None)
                problems.Add("Physics Prediction has no effect with Physics set to None.");
            if (EnableAreaOfInterest)
            {
                if (AoICellSizes == null || AoICellSizes.Length == 0)
                    problems.Add("Area of interest is enabled with no layer.");
                else
                    for (int i = 0; i < AoICellSizes.Length; i++)
                    {
                        Vector3 cell = AoICellSizes[i], world = AoIWorldSize;
                        if (cell.x <= 0f && cell.y <= 0f && cell.z <= 0f)
                            problems.Add($"Interest layer {i} has no cell size on any axis.");
                        else if ((cell.x > 0f && world.x <= 0f) || (cell.y > 0f && world.y <= 0f) || (cell.z > 0f && world.z <= 0f))
                            problems.Add($"Interest layer {i} cuts an axis AoI World Size has no size on, so all of that axis is one cell.");
                    }
            }

            int  groups      = MakeInterestGrid().GroupsNeeded;
            bool groupsShort = groups > MaxObjects + 1;
            if (groupsShort)
                problems.Add($"These settings need {groups} interest groups ({CustomInterestGroupCount} custom ones, and one per cell of area of interest), and Max Objects allows " +
                             $"{MaxObjects + 1}: use fewer, bigger cells, a smaller AoI World Size, or more Max Objects.");
            if (FullRateDistance > 0f && !EnableAreaOfInterest)
                problems.Add("Full Rate Distance has no effect without area of interest.");
            if (!groupsShort && !CoreAccepts(out string refusal))
                problems.Add($"Netick cannot start with these settings: {refusal}.");
        }

        private bool CoreAccepts(out string refusal)
        {
            NetickConfigData core = CoreConfig(NetworkStartMode.Server, default);
            (core.MaxGroups, core.SyncDivisors) = (MakeInterestGrid().GroupsNeeded + 1, core.SyncDivisors | UsesPerPeerRates);
            try
            {
                if (NetickWorld.TryValidateConfig(core, out refusal))
                    return true;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                refusal = null;   // no native library, or one of another version: starting says so
                return true;
            }

            refusal = refusal.Replace("MaxEntities", "Max Objects").Replace("MaxPeers", "Max Players").Replace("MaxConnections", "Max Players")
                             .Replace("MaxGroups", "interest groups").Replace("MtuBytes", "Max Datagram Bytes")
                             .Replace("MaxStateBytesPerTick", "Max State Bytes Per Tick")
                             .Replace("ReliableMaxMsgBytes", "Max Reliable Message Bytes")
                             .Replace("ReliableBufferBytes", "Reliable Buffer Bytes")
                             .Replace("MaxReliableFragmentsPerTick", "Max Reliable Fragments Per Tick")
                             .Replace("ReliableStateOverflow", "Reliable State Overflow");
            return false;
        }
    }
}
