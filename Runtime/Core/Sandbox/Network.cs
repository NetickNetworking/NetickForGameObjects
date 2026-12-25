using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Netick.Unity
{
    public enum NetworkStartMode
    {
        /// <summary>Authoritative server without a local player.</summary>
        Server,
        /// <summary>Authoritative server with a local player.</summary>
        Host,
        /// <summary>Host-client client: proxies the server's world and sends input.</summary>
        Client,
        /// <summary>Symmetric P2P peer in a room (<see cref="ITransportRoom"/>): authors its own objects, proxies others'.</summary>
        Peer,
        /// <summary>Authoritative server without a transport.</summary>
        SinglePlayer,
        /// <summary>Plays a recording: no transport, no simulation, every object a proxy.</summary>
        Replay,
    }

    /// <summary>What this process runs, from its sandboxes (<see cref="Network.StartMode"/>).</summary>
    public enum StartMode
    {
        /// <summary>No sandbox runs.</summary>
        None,
        Server       = (int)NetworkStartMode.Server + 1,
        Host         = (int)NetworkStartMode.Host + 1,
        Client       = (int)NetworkStartMode.Client + 1,
        Peer         = (int)NetworkStartMode.Peer + 1,
        SinglePlayer = (int)NetworkStartMode.SinglePlayer + 1,
        Replay       = (int)NetworkStartMode.Replay + 1,
        /// <summary>Several sandboxes run in this process.</summary>
        MultiplePeers,
    }

    /// <summary>Which physics engine the sandbox steps once per network tick.</summary>
    public enum PhysicsType { None, Physics3D, Physics2D }

    /// <summary>Where a sandbox runs NetworkRender each frame.</summary>
    public enum NetworkRenderInvokeOrder { Update, LateUpdate }

    /// <summary>What starts one sandbox: its mode, its transport and the rest that belongs to one start. Its settings come from
    /// <see cref="Config"/>. The Start* helpers on <see cref="Network"/> fill this for the common cases.</summary>
    public sealed class SandboxLaunchData
    {
        public NetworkStartMode             Mode       = NetworkStartMode.Host;
        /// <summary>Required except for <see cref="NetworkStartMode.SinglePlayer"/> and <see cref="NetworkStartMode.Replay"/>.</summary>
        public INetworkTransport            Transport;
        /// <summary>Local listen port; 0 for a pure dialer.</summary>
        public int                          Port;
        /// <summary>The settings the sandbox starts with; null takes the project's (<see cref="NetickConfig.Default"/>), or the
        /// defaults without one. The sandbox works on a copy it makes as it starts.</summary>
        public NetickConfig                 Config;
        /// <summary>The prefab list: the same one in the same order on every peer; null takes the config's.
        /// <see cref="NetworkSandbox.RegisterPrefab(NetworkObject, string)"/> adds others later.</summary>
        public IReadOnlyList<NetworkObject> Prefabs;
        /// <summary>Optional prefab instantiated as the sandbox GameObject. Its NetworkSceneHandler and
        /// NetworkEventsListener components serve this sandbox.</summary>
        public GameObject                   SandboxPrefab;
        /// <summary>Local peer id for clients and peers, and for a host when Host Migration is on; other server modes are peer 0. A client, or
        /// a peer that is not the session host, left Invalid is given an id by the session host when it connects.</summary>
        public NetworkPlayerId              LocalPeer;
        /// <summary>Who this member is across connections, such as an account id: a member that returns with
        /// the same identity is given its peer id back. 0 takes the transport's platform id
        /// (<see cref="ITransportIdentity"/>), else a token the sandbox makes.</summary>
        public ulong                        Identity;
        /// <summary>Clients: bytes a server or host reads before letting this peer in, up to 512
        /// (<see cref="NetworkSandbox.SetConnectionData"/>).</summary>
        public byte[]                       ConnectionData;
        /// <summary>Clients: join as a spectator (<see cref="NetworkSandbox.IsSpectator"/>).</summary>
        public bool                         Spectate;
        /// <summary>First scene of a non-primary session host, as a catalog index; -1 = the active scene.</summary>
        public int                          StartScene = -1;
        public string                       Name;
        /// <summary>Network conditions to simulate on the sandbox's connections, whatever its transport
        /// (<see cref="NetworkSandbox.NetworkConditions"/>). The sandbox takes a copy. Null takes, in the editor,
        /// the ones set in Tools > Netick > Sandboxes, and simulates none elsewhere.</summary>
        public NetworkConditions            NetworkConditions;
        /// <summary>The recording a <see cref="NetworkStartMode.Replay"/> sandbox plays.</summary>
        public ReplayClip                   ReplayClip;
        /// <summary>A file the replay sandbox plays instead, as it is read. The sandbox owns it.</summary>
        internal ReplayFileReader           ReplayReader;
        /// <summary>Tests: the bytes each reliable channel holds until acknowledged; 0 keeps the core's default.</summary>
        internal int                        ReliableBufferBytes;
    }

    /// <summary>Starts and keeps the process's sandboxes, which start and stop on their own at any time. One hidden
    /// instance updates them every frame, tracks the primary sandbox and owns the process's Unity state.</summary>
    [AddComponentMenu("")] // Netick adds it; it has no place on a user's object
    [DefaultExecutionOrder(-1000)] // tick the network before game MonoBehaviours each frame
    public sealed class Network : MonoBehaviour
    {
        private static readonly List<NetworkSandbox>  _sandboxes   = new();
        private static readonly List<ISceneOperation> _orphanLoads = new();
        private static Network                        _instance;

        /// <summary>All sandboxes currently running in this process.</summary>
        public static IReadOnlyList<NetworkSandbox> Sandboxes => _sandboxes;

        /// <summary>Raised as a sandbox starts each session, with the session's settings, before the behaviours on the sandbox object
        /// attach: a plugin adds its own there.</summary>
        public static event Action<NetworkSandbox> OnSandboxStarted;

        internal static void RaiseSandboxStarted(NetworkSandbox sandbox)
        {
            try
            {
                OnSandboxStarted?.Invoke(sandbox);
            }
            catch (Exception e)
            {
                sandbox.LogException(e);
            }
        }

        /// <summary>True while a sandbox runs in this process.</summary>
        public static bool IsRunning { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _sandboxes.Count > 0; }

        /// <summary>The hidden object that runs the sandboxes; null while none runs.</summary>
        public static Network Instance { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _sandboxes.Count > 0 ? _instance : null; }

        /// <summary>What this process runs: its one sandbox's mode, <see cref="Unity.StartMode.MultiplePeers"/> for several,
        /// <see cref="Unity.StartMode.None"/> for none. Sandboxes of any mode can start and stop at any time.</summary>
        public static StartMode StartMode => _sandboxes.Count switch
        {
            0 => StartMode.None,
            1 => (StartMode)((int)_sandboxes[0].StartMode + 1),
            _ => StartMode.MultiplePeers
        };

        /// <summary>The game version of a sandbox started from the project's config: its Game Version, else the
        /// application's. A peer of another version is refused.</summary>
        public static string GameVersion => NetickConfig.Default != null ? NetickConfig.Default.VersionOrApplication : Application.version;

        /// <summary>The sandbox using Unity's active scene and default physics scene, or null. The first
        /// sandbox started while none is primary becomes primary; others run in isolated scenes.</summary>
        public static NetworkSandbox Primary { get; private set; }

        /// <summary>The visible sandbox receiving local input, or null.</summary>
        public static NetworkSandbox Focused { get; private set; }

        /// <summary>True in batch mode (dedicated servers, CI).</summary>
        public static bool IsHeadless { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Headless ?? Application.isBatchMode; }

        internal static bool? Headless;

        /// <summary>The version of Netick for GameObjects.</summary>
        public const string Version = "0.5.11";

        internal static NetworkConditions EditorStartConditions;
        internal static bool              EditorStartConditionsForServers;

        internal static NetworkConditions StartConditionsFor(SandboxLaunchData d)
        {
            if (d.NetworkConditions != null)
                return d.NetworkConditions;
            bool player = d.Mode is NetworkStartMode.Client or NetworkStartMode.Peer;
            return Application.isEditor && (player || EditorStartConditionsForServers) ? EditorStartConditions : null;
        }

        /// <summary>The room service this process runs (<see cref="RunRoomService"/>), or null.</summary>
        public static RoomService RoomService { get; private set; }

        internal static event Action<RoomService> RoomServiceStarted;

        /// <summary>Run a room service in this process on <paramref name="port"/>, or keep the one already running there.
        /// Throws <see cref="System.Net.Sockets.SocketException"/> when another process holds the port. The service
        /// ends with the process, every room with it, so a game's members need one that runs on its own; the editor
        /// runs one for the sandboxes it plays (Tools > Netick > Sandboxes).</summary>
        public static RoomService RunRoomService(int port = RoomService.DefaultPort)
        {
            if (RoomService is { IsRunning: true } running && running.Port == port)
                return running;
            StopRoomService();
            var service = new RoomService(port);
            service.Start();
            RoomService = service;
            RoomServiceStarted?.Invoke(service);
            return service;
        }

        public static void StopRoomService()
        {
            RoomService?.Stop();
            RoomService = null;
        }

        /// <summary>Start a sandbox. Any number may run at once, started or stopped at any time.</summary>
        public static NetworkSandbox Start(SandboxLaunchData launch)
        {
            if (launch == null)
                throw new ArgumentNullException(nameof(launch));
            if (launch.Transport == null && launch.Mode != NetworkStartMode.SinglePlayer && launch.Mode != NetworkStartMode.Replay)
                throw new ArgumentException($"{launch.Mode} needs a transport.", nameof(launch));
            if (launch.Mode == NetworkStartMode.Replay && launch.ReplayReader == null && (launch.ReplayClip == null || launch.ReplayClip.Info.FrameCount == 0))
                throw new ArgumentException("A replay sandbox needs a recording.", nameof(launch));
            if (launch.Mode == NetworkStartMode.Peer && launch.Transport is not ITransportRoom { InRoom: true })
                throw new ArgumentException("A peer starts in a room: a transport that is in one, such as a Steam lobby (FacepunchTransport.Lobby) " +
                                            "or, for development, the room service (UdpTransport.Room).", nameof(launch));

            EnsureInstance();
            Application.runInBackground = true;   // several sandboxes or a server must not stall unfocused

            var go = launch.SandboxPrefab != null ? Instantiate(launch.SandboxPrefab) : new GameObject();
            if (Application.isPlaying)
                DontDestroyOnLoad(go);
            if (!go.TryGetComponent(out NetworkSandbox sandbox))
                sandbox = go.AddComponent<NetworkSandbox>();

            bool primary = Primary == null;
            if (primary)
                Primary = sandbox;
            _sandboxes.Add(sandbox);
            try
            {
                sandbox.Init(launch, primary);
            }
            catch
            {
                _sandboxes.Remove(sandbox);
                if (primary)
                    Primary = null;
                Destroy(go);
                UpdateLeftBehind();
                throw;
            }

            if (!sandbox.IsRunning)
                return sandbox;
            sandbox.PhysicsRetained = true;
            RetainPhysics(sandbox.PhysicsType, sandbox.TickRate);
            if (Focused == null)
                Focus(sandbox);
            else
                sandbox.SetFocused(false);
            return sandbox;
        }

        /// <summary>Start a sandbox for each entry, in order.</summary>
        public static List<NetworkSandbox> Launch(IReadOnlyList<SandboxLaunchData> sandboxes)
        {
            var started = new List<NetworkSandbox>(sandboxes.Count);
            try
            {
                for (int i = 0; i < sandboxes.Count; i++)
                    started.Add(Start(sandboxes[i]));
            }
            catch
            {
                for (int i = started.Count - 1; i >= 0; i--)
                    started[i].Shutdown();
                throw;
            }

            return started;
        }

        /// <summary>Host (peer 0) with a local player, from <paramref name="config"/> or the project's (<see cref="NetickConfig.Default"/>),
        /// with <paramref name="prefabs"/> as its prefab list.</summary>
        public static NetworkSandbox StartAsHost(INetworkTransport transport, int port, IReadOnlyList<NetworkObject> prefabs, NetickConfig config = null, GameObject sandboxPrefab = null)
            => Start(new SandboxLaunchData { Mode = NetworkStartMode.Host, Transport = transport, Port = port, Prefabs = prefabs, Config = config, SandboxPrefab = sandboxPrefab });

        /// <summary>Dedicated server (peer 0) without a local player, from <paramref name="config"/> or the project's.</summary>
        public static NetworkSandbox StartAsServer(INetworkTransport transport, int port, IReadOnlyList<NetworkObject> prefabs, NetickConfig config = null, GameObject sandboxPrefab = null)
            => Start(new SandboxLaunchData { Mode = NetworkStartMode.Server, Transport = transport, Port = port, Prefabs = prefabs, Config = config, SandboxPrefab = sandboxPrefab });

        /// <summary>Host-client client, from <paramref name="config"/> or the project's. An Invalid <paramref name="localPeer"/> has
        /// the server give it a peer id.</summary>
        public static NetworkSandbox StartAsClient(
            INetworkTransport            transport,
            int                          port,
            NetworkPlayerId              localPeer,
            IReadOnlyList<NetworkObject> prefabs,
            NetickConfig                 config        = null,
            GameObject                   sandboxPrefab = null)
            => Start(new SandboxLaunchData
            {
                Mode          = NetworkStartMode.Client,
                Transport     = transport,
                Port          = port,
                LocalPeer     = localPeer,
                Prefabs       = prefabs,
                Config        = config,
                SandboxPrefab = sandboxPrefab
            });

        /// <summary>Symmetric P2P peer, from <paramref name="config"/> or the project's, in the room <paramref name="transport"/> is in
        /// (<see cref="ITransportRoom"/>). The room's owner hosts the session: the others take its settings, scenes and scene objects.</summary>
        public static NetworkSandbox StartAsPeer(
            INetworkTransport            transport,
            int                          port,
            NetworkPlayerId              localPeer,
            IReadOnlyList<NetworkObject> prefabs,
            NetickConfig                 config        = null,
            GameObject                   sandboxPrefab = null)
            => Start(new SandboxLaunchData
            {
                Mode          = NetworkStartMode.Peer,
                Transport     = transport,
                Port          = port,
                LocalPeer     = localPeer,
                Prefabs       = prefabs,
                Config        = config,
                SandboxPrefab = sandboxPrefab
            });

        /// <summary>Offline authoritative sandbox with a local player and no transport, from <paramref name="config"/> or the project's.</summary>
        public static NetworkSandbox StartAsSinglePlayer(IReadOnlyList<NetworkObject> prefabs, NetickConfig config = null, GameObject sandboxPrefab = null)
            => Start(new SandboxLaunchData { Mode = NetworkStartMode.SinglePlayer, Prefabs = prefabs, Config = config, SandboxPrefab = sandboxPrefab });

        /// <summary>Play a recording in a sandbox of its own: no transport and no simulation. Objects
        /// spawn as a client's proxies do and <see cref="NetworkSandbox.Replay"/> controls the clock
        /// (pause, speed, seek); it holds at the end until <see cref="NetworkSandbox.Shutdown"/>. Null when
        /// the recording was made by a game version other than <paramref name="config"/>'s (or the project's) or with a prefab list
        /// other than <paramref name="prefabs"/>: it would not play back right. The clip stays yours: keep it until the sandbox shuts down.</summary>
        public static NetworkSandbox StartAsReplay(ReplayClip clip, IReadOnlyList<NetworkObject> prefabs, NetickConfig config = null, GameObject sandboxPrefab = null)
        {
            if (clip == null || Refused("The recording", clip.Info.GameVersion, clip.Info.ContentFingerprint, prefabs, config))
                return null;
            return Start(new SandboxLaunchData { Mode = NetworkStartMode.Replay, ReplayClip = clip, Prefabs = prefabs, Config = config, SandboxPrefab = sandboxPrefab });
        }

        private static bool Refused(string what, string recorded, ulong recordedPrefabs, IReadOnlyList<NetworkObject> prefabs, NetickConfig config)
        {
            config = config != null ? config : NetickConfig.Default;
            ulong  ours = NetworkSandbox.PrefabFingerprint(prefabs ?? config?.Prefabs, config != null && config.IncludeInactiveObjects);
            string why  = Replay.Mismatch(recorded, recordedPrefabs, config != null ? config.VersionOrApplication : Application.version, ours);
            if (why != null)
                NetickLogger.LogError($"[Netick] {what} cannot be played: {why}.");
            return why != null;
        }

        /// <summary>Where recordings go by default: a folder for this version of the application in
        /// <c>Application.persistentDataPath</c>. Set it to keep them elsewhere.</summary>
        public static string ReplaysFolder
        {
            get => _replaysFolder ??= System.IO.Path.Combine(Application.persistentDataPath, "replays", Application.version);
            set => _replaysFolder = value;
        }

        private static string _replaysFolder;

        /// <summary>A new file in <see cref="ReplaysFolder"/> to record to:
        /// <c>Recorder.Start(file: Network.NewReplayPath())</c>.</summary>
        public static string NewReplayPath() => ReplayFile.NewPath(ReplaysFolder);

        /// <summary>The recording in <see cref="ReplaysFolder"/> written last; null when there is none.</summary>
        public static string LatestReplay() => ReplayFile.Latest(ReplaysFolder);

        /// <summary>What the replay file at <paramref name="path"/> holds, without playing it. It is a
        /// <see cref="ReplayFileStatus.VersionMismatch"/> when recorded by a game version other than
        /// <paramref name="gameVersion"/> (by default the application's), or, when
        /// <paramref name="prefabs"/> are given, with another prefab list.</summary>
        public static ReplayInfo ReadReplayInfo(string path, IReadOnlyList<NetworkObject> prefabs = null, string gameVersion = null)
            => ReplayFile.ReadInfo(path, gameVersion ?? GameVersion,
                prefabs != null ? NetworkSandbox.PrefabFingerprint(prefabs, NetickConfig.Default != null && NetickConfig.Default.IncludeInactiveObjects) : null);

        /// <summary><see cref="ReadReplayInfo"/> on a background thread when
        /// <see cref="ReplayFile.UseThreads"/> allows; otherwise it completes at once.</summary>
        public static System.Threading.Tasks.Task<ReplayInfo> ReadReplayInfoAsync(string path, IReadOnlyList<NetworkObject> prefabs = null, string gameVersion = null)
            => ReplayFile.ReadInfoAsync(path, gameVersion ?? GameVersion,
                prefabs != null ? NetworkSandbox.PrefabFingerprint(prefabs, NetickConfig.Default != null && NetickConfig.Default.IncludeInactiveObjects) : null);

        /// <summary>A client that joins as a spectator: it watches and does not play
        /// (<see cref="NetworkSandbox.IsSpectator"/>). The server can make it a player later
        /// (<see cref="NetworkSandbox.SetSpectator"/>).</summary>
        public static NetworkSandbox StartAsSpectator(INetworkTransport transport, int port, IReadOnlyList<NetworkObject> prefabs, NetickConfig config = null, GameObject sandboxPrefab = null)
            => Start(new SandboxLaunchData
            {
                Mode          = NetworkStartMode.Client,
                Spectate      = true,
                Transport     = transport,
                Port          = port,
                Prefabs       = prefabs,
                Config        = config,
                SandboxPrefab = sandboxPrefab
            });

        /// <summary>Play a recording from a file; null when the file is not one, or was recorded by
        /// another game version or with another prefab list (<see cref="ReadReplayInfo"/>
        /// tells in advance). The file is read as it plays, a little ahead of the moment shown, so
        /// memory does not grow with its length.</summary>
        public static NetworkSandbox StartAsReplay(string path, IReadOnlyList<NetworkObject> prefabs, NetickConfig config = null, GameObject sandboxPrefab = null)
        {
            ReplayFileReader file = ReplayFileReader.Open(path);
            if (file == null)
            {
                NetickLogger.LogError($"[Netick] '{path}' is not a recording.");
                return null;
            }

            if (Refused($"'{path}'", file.Info.GameVersion, file.Info.ContentFingerprint, prefabs, config))
            {
                file.Dispose();
                return null;
            }

            try
            {
                return Start(new SandboxLaunchData { Mode = NetworkStartMode.Replay, ReplayReader = file, Prefabs = prefabs, Config = config, SandboxPrefab = sandboxPrefab });
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        /// <summary>Start a sandbox from a config asset. <paramref name="localPeer"/> is the peer id
        /// of a client or peer; server modes are peer 0.</summary>
        public static NetworkSandbox Start(NetickConfig config, NetworkStartMode mode, INetworkTransport transport, int port = 0, NetworkPlayerId localPeer = default)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));
            return Start(new SandboxLaunchData { Mode = mode, Transport = transport, Port = port, LocalPeer = localPeer, Config = config });
        }

        /// <summary>Host from the project's config (<see cref="NetickConfig.Default"/>), or from <paramref name="config"/>.</summary>
        public static NetworkSandbox StartAsHost(INetworkTransport transport, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
            => FromConfig(config, NetworkStartMode.Host, transport, port, sandboxPrefab);

        /// <summary>Dedicated server from the project's config, or from <paramref name="config"/>.</summary>
        public static NetworkSandbox StartAsServer(INetworkTransport transport, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
            => FromConfig(config, NetworkStartMode.Server, transport, port, sandboxPrefab);

        /// <summary>Client from the project's config, or from <paramref name="config"/>; the server gives it its peer id.</summary>
        public static NetworkSandbox StartAsClient(INetworkTransport transport, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
            => FromConfig(config, NetworkStartMode.Client, transport, port, sandboxPrefab);

        /// <summary>Peer from the project's config (<see cref="NetickConfig.Default"/>), or from <paramref name="config"/>,
        /// in the room <paramref name="transport"/> is in (<see cref="ITransportRoom"/>). The room's owner hosts the session
        /// and gives the other members their peer ids.</summary>
        public static NetworkSandbox StartAsPeer(INetworkTransport transport, int port = 0, GameObject sandboxPrefab = null, NetickConfig config = null)
            => FromConfig(config, NetworkStartMode.Peer, transport, port, sandboxPrefab);

        /// <summary>Spectator from the project's config, or from <paramref name="config"/>: a client that watches
        /// (<see cref="NetworkSandbox.IsSpectator"/>).</summary>
        public static NetworkSandbox StartAsSpectator(INetworkTransport transport, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
            => FromConfig(config, NetworkStartMode.Client, transport, port, sandboxPrefab, spectate: true);

        /// <summary>Offline sandbox from the project's config, or from <paramref name="config"/>.</summary>
        public static NetworkSandbox StartAsSinglePlayer(GameObject sandboxPrefab = null, NetickConfig config = null)
            => FromConfig(config, NetworkStartMode.SinglePlayer, null, 0, sandboxPrefab);

        /// <summary>Host over a transport asset, from the project's config or from <paramref name="config"/>.</summary>
        public static NetworkSandbox StartAsHost(NetworkTransportProvider transport, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
            => StartAsHost(Make(transport), port, sandboxPrefab, config);

        /// <summary>Dedicated server over a transport asset, from the project's config or from <paramref name="config"/>.</summary>
        public static NetworkSandbox StartAsServer(NetworkTransportProvider transport, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
            => StartAsServer(Make(transport), port, sandboxPrefab, config);

        /// <summary>Client over a transport asset, from the project's config or from <paramref name="config"/>.
        /// Dial the server with <see cref="NetworkSandbox.Connect(string, int)"/>.</summary>
        public static NetworkSandbox StartAsClient(NetworkTransportProvider transport, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
            => StartAsClient(Make(transport), port, sandboxPrefab, config);

        /// <summary>Client over a transport asset, a pure dialer, from the project's config or from <paramref name="config"/>.</summary>
        public static NetworkSandbox StartAsClient(NetworkTransportProvider transport, GameObject sandboxPrefab = null, NetickConfig config = null)
            => StartAsClient(Make(transport), 0, sandboxPrefab, config);

        /// <summary>Peer over a transport asset, from the project's config or from <paramref name="config"/>,
        /// in the room its transport is in (<see cref="ITransportRoom"/>).</summary>
        public static NetworkSandbox StartAsPeer(NetworkTransportProvider transport, int port = 0, GameObject sandboxPrefab = null, NetickConfig config = null)
            => StartAsPeer(Make(transport), port, sandboxPrefab, config);

        /// <summary>Client over a transport asset that dials <paramref name="address"/>:<paramref name="port"/> at once.</summary>
        public static NetworkSandbox StartAsClient(NetworkTransportProvider transport, string address, int port, GameObject sandboxPrefab = null, NetickConfig config = null)
        {
            NetworkSandbox client = StartAsClient(Make(transport), 0, sandboxPrefab, config);
            try
            {
                client.Connect(address, port);
            }
            catch
            {
                client.Shutdown();
                throw;
            }

            return client;
        }

        private static INetworkTransport Make(NetworkTransportProvider transport)
            => transport != null ? transport.MakeTransportInstance() : throw new ArgumentNullException(nameof(transport));

        private static NetworkSandbox FromConfig(NetickConfig config, NetworkStartMode mode, INetworkTransport transport, int port, GameObject sandboxPrefab, bool spectate = false)
        {
            if (config == null)
                config = NetickConfig.Default;
            if (config == null)
                throw new InvalidOperationException("There is no Netick Config to start from: create the project's with Tools > Netick > Settings, " +
                                                    "or pass a NetickConfig asset or a prefab list.");
            return Start(new SandboxLaunchData { Mode = mode, Transport = transport, Port = port, Config = config, SandboxPrefab = sandboxPrefab, Spectate = spectate });
        }

        /// <summary>Start a host or server (<paramref name="mode"/>) and <paramref name="clients"/> clients
        /// from one config asset in this process, each in its own sandbox: a whole session in one editor.
        /// Member i is peer i and uses <paramref name="transport"/>(i); the server listens on
        /// <paramref name="port"/> and the clients' transports dial it.</summary>
        public static List<NetworkSandbox> Start(NetickConfig config, NetworkStartMode mode, int clients, Func<int, INetworkTransport> transport, int port = 0)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));
            if (mode is not (NetworkStartMode.Host or NetworkStartMode.Server))
                throw new ArgumentException("A session with clients starts from a host or a server.", nameof(mode));
            if (clients < 0)
                throw new ArgumentOutOfRangeException(nameof(clients));
            var started = new List<NetworkSandbox>(clients + 1);
            try
            {
                started.Add(Start(config, mode, transport(0), port));
                for (int i = 1; i <= clients; i++)
                    started.Add(Start(config, NetworkStartMode.Client, transport(i), 0, new NetworkPlayerId(i)));
            }
            catch
            {
                for (int i = started.Count - 1; i >= 0; i--)
                    started[i].Shutdown();
                throw;
            }

            return started;
        }

        /// <summary>Show <paramref name="sandbox"/> and route local input to it; every other sandbox is
        /// hidden and stops reading input.</summary>
        public static void Focus(NetworkSandbox sandbox)
        {
            if (sandbox == null || !sandbox.IsRunning)
                return;
            Focused = sandbox;
            var snapshot = _sandboxes.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
                if (snapshot[i].IsRunning)
                    snapshot[i].SetFocused(snapshot[i] == sandbox);
        }

        /// <summary>Shut down every sandbox. Calls made inside Netick callbacks complete at the end of
        /// that sandbox's frame.</summary>
        public static void Shutdown()
        {
            for (int i = _sandboxes.Count - 1; i >= 0; i--)
                if (i < _sandboxes.Count)
                    _sandboxes[i].Shutdown();
        }

        internal static void UnloadWhenLoaded(ISceneOperation op)
        {
            if (op != null)
                _orphanLoads.Add(op);
        }

        internal static void OnShutdown(NetworkSandbox s)
        {
            _sandboxes.Remove(s);
            if (Primary == s)
                Primary = null;
            if (s.PhysicsRetained)
            {
                s.PhysicsRetained = false;
                ReleasePhysics(s.PhysicsType);
            }

            if (Focused == s)
            {
                Focused = null;
                NetworkSandbox next = null;
                for (int i = 0; i < _sandboxes.Count && next == null; i++)
                    if (_sandboxes[i].IsPlayer)
                        next = _sandboxes[i];
                if (next == null && _sandboxes.Count > 0)
                    next = _sandboxes[0];
                Focus(next);
            }

            UpdateLeftBehind();
        }

        private static readonly List<Scene>      _leftBehind      = new();
        private static readonly HiddenViews      _leftBehindViews = new();
        private static readonly List<GameObject> _leftBehindRoots = new();

        internal static void LeaveBehind(Scene scene)
        {
            if (scene.IsValid() && scene.isLoaded && !_leftBehind.Contains(scene))
                _leftBehind.Add(scene);
        }

        internal static bool TakeLeftBehind(Scene scene)
        {
            for (int i = _leftBehind.Count - 1; i >= 0; i--)
                if (!_leftBehind[i].IsValid() || !_leftBehind[i].isLoaded)
                    _leftBehind.RemoveAt(i);
            bool left = _leftBehind.Remove(scene);
            UpdateLeftBehind();
            return left;
        }

        // A scene left behind belongs to no sandbox, so it never shows over the focused one: hidden while any sandbox runs.
        private static void UpdateLeftBehind()
        {
            _leftBehindViews.ShowAll();
            if (_sandboxes.Count == 0)
                return;
            for (int i = 0; i < _leftBehind.Count; i++)
                if (_leftBehind[i].IsValid() && _leftBehind[i].isLoaded)
                {
                    _leftBehind[i].GetRootGameObjects(_leftBehindRoots);
                    for (int r = 0; r < _leftBehindRoots.Count; r++)
                        _leftBehindViews.Hide(_leftBehindRoots[r]);
                }

            _leftBehindRoots.Clear();
        }

        internal static bool OwnsScene(Scene scene, NetworkSandbox except)
        {
            for (int i = 0; i < _sandboxes.Count; i++)
                if (_sandboxes[i] != except && _sandboxes[i].OwnsScene(scene))
                    return true;
            return false;
        }

        private static void EnsureInstance()
        {
            if (_instance != null)
                return;
            var go = new GameObject("Netick") { hideFlags = HideFlags.HideInHierarchy };
            if (Application.isPlaying)
                DontDestroyOnLoad(go);
            _instance                = go.AddComponent<Network>();
            SceneManager.sceneLoaded += OnUnitySceneLoaded;
            NetickWorld.SetAssertHandler(OnCoreAssert);
            Application.quitting -= OnQuitting;
            Application.quitting += OnQuitting;
        }

        // Quitting, and leaving play mode in the Editor, comes before any object is destroyed. Stopping the sandboxes
        // closes their recordings; quitting the player ends the threads writing them, so let those finish first.
        private static void OnQuitting()
        {
            Shutdown();
            ReplayFile.WaitForWrites();
            if (!Application.isEditor)
                StopRoomService();
        }

        // Unity shows nothing of what the native library prints, so without this the process just ends.
        private static void OnCoreAssert(string message, string file, int line)
            => NetickLogger.LogError($"[Netick] An internal check failed and the process will now end: {message} ({System.IO.Path.GetFileName(file)}:{line}). Please report it.");

        private static readonly List<GameObject> _orphanRoots = new();

        // Prevents Start/Update on objects in a dying isolated scene while UnloadSceneAsync runs.
        internal static void DeactivateSceneRoots(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded)
                return;
            scene.GetRootGameObjects(_orphanRoots);
            for (int i = 0; i < _orphanRoots.Count; i++)
                if (_orphanRoots[i] != null && _orphanRoots[i].activeSelf)
                    _orphanRoots[i].SetActive(false);
            _orphanRoots.Clear();
        }

        // Before Start runs on the new scene's objects, so process-wide objects in a non-primary copy
        // never initialize.
        private static void OnUnitySceneLoaded(Scene scene, LoadSceneMode mode)
        {
            for (int i = _orphanLoads.Count - 1; i >= 0; i--)
                if (_orphanLoads[i].Scene == scene)
                {
                    DeactivateSceneRoots(scene);
                    if (_orphanLoads[i].IsDone)
                    {
                        SceneManager.UnloadSceneAsync(scene);
                        _orphanLoads.RemoveAt(i);
                    }

                    return;
                }

            for (int i = 0; i < _sandboxes.Count; i++)
                _sandboxes[i].OnUnitySceneLoaded(scene);
        }

        // Netick steps each sandbox's physics scene, so Unity must not.

        private static int              _physics3D, _physics2D;
        private static SimulationMode   _saved3D;
        private static SimulationMode2D _saved2D;
        private static float            _savedFixedDeltaTime;

        private static void RetainPhysics(PhysicsType type, float tickRate)
        {
            if (type == PhysicsType.None)
                return;
            if (_physics3D + _physics2D == 0)
                _savedFixedDeltaTime = Time.fixedDeltaTime;
            if (type == PhysicsType.Physics3D && _physics3D++ == 0)
            {
                _saved3D               = Physics.simulationMode;
                Physics.simulationMode = SimulationMode.Script;
            }

            if (type == PhysicsType.Physics2D && _physics2D++ == 0)
            {
                _saved2D                 = Physics2D.simulationMode;
                Physics2D.simulationMode = SimulationMode2D.Script;
            }

            ApplyPhysicsTimestep(type, tickRate);
        }

        internal static void ApplyPhysicsTimestep(PhysicsType type, float tickRate)
        {
            if (type != PhysicsType.None && _physics3D + _physics2D > 0 && tickRate > 0f)
                Time.fixedDeltaTime = 1f / tickRate;
        }

        private static void ReleasePhysics(PhysicsType type)
        {
            if (type == PhysicsType.None)
                return;
            if (type == PhysicsType.Physics3D && _physics3D > 0 && --_physics3D == 0)
                Physics.simulationMode = _saved3D;
            if (type == PhysicsType.Physics2D && _physics2D > 0 && --_physics2D == 0)
                Physics2D.simulationMode = _saved2D;
            if (_physics3D + _physics2D == 0 && _savedFixedDeltaTime > 0f)
            {
                Time.fixedDeltaTime  = _savedFixedDeltaTime;
                _savedFixedDeltaTime = 0f;
            }
        }

        private readonly List<NetworkSandbox> _scratch = new();

        private void Update()
        {
            _scratch.Clear();
            _scratch.AddRange(_sandboxes); // snapshot: a frame may start or stop sandboxes
            float dt = Time.deltaTime;
            try
            {
                for (int i = 0; i < _scratch.Count; i++)
                    if (_scratch[i].IsRunning)
                        _scratch[i].FrameUpdate(dt, render: _scratch[i].RenderInvokeOrder == NetworkRenderInvokeOrder.Update);
            }
            finally
            {
                _scratch.Clear();
            }

            for (int i = _orphanLoads.Count - 1; i >= 0; i--)
            {
                if (!_orphanLoads[i].IsDone)
                    continue;
                var scene = _orphanLoads[i].Scene;
                if (scene.IsValid() && scene.isLoaded)
                {
                    DeactivateSceneRoots(scene);
                    SceneManager.UnloadSceneAsync(scene);
                }

                _orphanLoads.RemoveAt(i);
            }
        }

        // The renders that run after every game Update: this object's LateUpdate comes before the game's.
        private void LateUpdate()
        {
            _scratch.Clear();
            _scratch.AddRange(_sandboxes);
            float dt = Time.deltaTime;
            try
            {
                for (int i = 0; i < _scratch.Count; i++)
                    if (_scratch[i].IsRunning && _scratch[i].RenderInvokeOrder == NetworkRenderInvokeOrder.LateUpdate)
                        _scratch[i].RenderFrame(dt);
            }
            finally
            {
                _scratch.Clear();
            }
        }

        private void OnDestroy()
        {
            Shutdown();
            _orphanLoads.Clear();
            _leftBehindViews.ShowAll();
            _leftBehind.Clear();
            SceneManager.sceneLoaded -= OnUnitySceneLoaded;
            if (_instance == this)
                _instance = null;
        }
    }
}
