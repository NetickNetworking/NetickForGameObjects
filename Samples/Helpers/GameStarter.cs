using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Netick;
using Netick.Unity;
using UnityEngine;
using UnityEngine.Serialization;
using Network = Netick.Unity.Network;

namespace Netick.Samples
{
    /// <summary>A quick-start panel: start hosts, servers and clients in this process at any time, several at once,
    /// over a transport asset (in-process loopback when none is set), a single player sandbox, or a replay of the
    /// latest recording; connect and disconnect them, and choose which sandbox you see. Every sandbox starts from the
    /// project's Netick Config, as one the game starts does, so they can join each other. <see cref="Topologies"/>
    /// limits the panel to the kinds of session the game and its transport support.
    ///
    /// <para>Join Room, on the panel's Rooms tab, adds a member to a room of a <see cref="RoomService"/> over UDP.
    /// Peer-to-peer sessions start there, since a peer always starts in a room, and host-client ones can, to try host
    /// migration. The room's owner is the host, and when it leaves or crashes the room names another member, to which
    /// every sandbox migrates. In the editor, the service runs in the editor when it is on this machine.</para>
    ///
    /// <para>Batch-mode builds start a dedicated server on their own, unless a session is already running. Game code
    /// can fill <see cref="Prefabs"/> and hook <see cref="SandboxStarted"/>. Each sandbox's copy of the scene has a
    /// starter; the first one enabled shows the panel.</para></summary>
    [AddComponentMenu("Netick/Samples/Game Starter")]
    public sealed class GameStarter : MonoBehaviour
    {
        // A column of flat dark buttons at the top left while nothing runs; once sandboxes run, their rows
        // move to the top right, leaving the top left to Network Info.

        public enum AutoStartMode { None, Host, Server, Client, HostAndClients, ServerAndClients }

        /// <summary>The kinds of session the panel starts, as the game and its transport support them.</summary>
        public enum Topologies
        {
            /// <summary>A host or dedicated server and its clients.</summary>
            HostAndClients,
            /// <summary>Peers in a room, each connected to every other; the room's owner hosts.</summary>
            PeerToPeer,
            /// <summary>Either.</summary>
            Both,
        }

        /// <summary>The panel's tabs: one starts sandboxes at an address, the other adds members to a room.</summary>
        public enum PanelTab
        {
            /// <summary>Hosts, servers, clients, single player and replays, at an address.</summary>
            Start,
            /// <summary>Members of a room of the room service: peer-to-peer, or host-client to try host migration.</summary>
            Rooms,
        }

        public enum RoomTopology
        {
            /// <summary>The room's owner is the host, every other member its client.</summary>
            HostAndClients,
            /// <summary>Every member connects to every other, the room's owner as the session host.</summary>
            Peers,
        }

        [Header("Content")]
        [Tooltip("The settings and prefabs every sandbox starts with. Empty: the project's (Tools > Netick > Settings).")]
        [SerializeField] private NetickConfig        _config;
        [Tooltip("Prefabs in place of the config's: the same list, in the same order, on every peer. Empty: the config's.")]
        [SerializeField] private List<NetworkObject> _prefabs = new();
        [Tooltip("A sandbox prefab in place of the config's (scene handler, event listeners). Empty: the config's.")]
        [FormerlySerializedAs("SandboxPrefab")]
        [SerializeField] private GameObject          _sandboxPrefab;

        [Header("Network")]
        [Tooltip("A transport asset (Create > Netick > Transport), which also holds simulated latency and loss. Empty: in-process loopback.")]
        [FormerlySerializedAs("Transport")]
        [SerializeField] private NetworkTransportProvider _transport;
        [FormerlySerializedAs("ServerIPAddress")]
        [SerializeField] private string                   _address = "127.0.0.1";
        [FormerlySerializedAs("Port")]
        [SerializeField] private int                      _port    = 7777;

        [Header("Start")]
        [Tooltip("The kinds of session the panel starts: a host or server and clients, peer-to-peer in a room, or both. Offer those the game " +
                 "and its transport support.")]
        [SerializeField] private Topologies       _topologies         = Topologies.Both;
        [Tooltip("The panel's tab when it opens.")]
        [SerializeField] private PanelTab         _tab                = PanelTab.Start;
        [SerializeField] private AutoStartMode    _autoStart          = AutoStartMode.None;
        [Tooltip("Clients that Host + Clients and Server + Clients start, from Auto Start or the panel.")]
        [FormerlySerializedAs("Clients")]
        [SerializeField, Range(1, 8)] private int _autoClients        = 1;
        [Tooltip("Batch-mode builds start a dedicated server, when the panel starts hosts and clients.")]
        [SerializeField] private bool             _serverInBatchMode  = true;
        [SerializeField] private int              _batchModeFrameRate = 120;

        [Header("Rooms")]
        [Tooltip("Show the Rooms tab, which adds members to a room of the room service over UDP: where peer-to-peer sessions start. Off for a game " +
                 "whose transport is not UDP.")]
        [SerializeField] private bool         _rooms        = true;
        [Tooltip("The room service members join, as host:port. In the editor, Join Room runs it in the editor when it is on this machine and none answers; for builds, run it on its own (Tools > Netick > Sandboxes > Room Service).")]
        [SerializeField] private string       _roomService  = "127.0.0.1:7010";
        [SerializeField] private string       _roomName     = "Room";
        [Tooltip("How members connect, when Topologies is Both. Host And Clients: the room's owner is the host, every other member its client; another member " +
                 "takes over as host only with Host Migration on in the Netick Config. Peers: every member connects to every other, the room's owner as the session host.")]
        [SerializeField] private RoomTopology _roomTopology = RoomTopology.HostAndClients;

        private readonly List<NetworkSandbox>                   _rows    = new();
        private readonly HashSet<NetworkSandbox>                _dialing = new();
        private readonly List<RoomServiceClient>                _joining = new();
        private readonly List<(NetworkPlayerId, long)>          _links   = new();
        private Action<NetworkSandbox, ConnectionFailedReason>  _dialFailed;
        private Action<NetworkSandbox>                          _leaveRoom;
        private Action<NetworkSandbox, NetworkDisconnectReason> _sessionOver;
        private string                                          _portText;
        private int                                             _portShown, _members;
        private bool                                            _clients, _inRoom, _bornWithSandbox;
        private readonly List<(string head, string stats)>      _rowText = new();
        private float                                           _nextText;
        private NetworkSandbox                                  _focusShown;
        private int                                             _labelsFor;
        private string                                          _withClients;
        private Texture2D                                       _normal, _hover, _selected;
        private GUIStyle                                        _button, _chosen, _label, _small, _field;

        private static readonly List<GameStarter> _enabled       = new();   // the first shows the panel
        internal static float                     TopRightBottom;
        /// <summary>True while a starter is drawing its running-sandboxes panel in the top-right corner.</summary>
        public static bool IsDrawingRunningPanel { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => TopRightBottom > 0f; }
        private static readonly string[]          Tabs           = { "Start", "Rooms" };
        private static readonly string[]          RoomTopologies = { "Host + Clients", "P2P" };
        private const float                       Margin         = 27f, Top = 20f, Column = 200f, Row = 20f, Gap = 5f;

        /// <summary>Prefabs in place of the config's, passed to every sandbox; empty keeps the config's. Fill it before the first start.</summary>
        public List<NetworkObject> Prefabs => _prefabs;

        /// <summary>Whether clients started here predict the objects they provide input for; null keeps the config's choice.</summary>
        public bool? PredictClients { get; set; }

        /// <summary>Raised for every sandbox this starter starts, before its first frame.</summary>
        public event Action<NetworkSandbox> SandboxStarted;

        /// <summary>The room service Join Room uses, as host:port.</summary>
        public string RoomServiceAddress { get => _roomService; set => _roomService = value; }

        public string RoomName { get => _roomName; set => _roomName = value; }

        /// <summary>The panel's tab while nothing runs.</summary>
        public PanelTab Tab { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _tab; [MethodImpl(MethodImplOptions.AggressiveInlining)] set => _tab = value; }

        /// <summary>The kinds of session the panel offers.</summary>
        public Topologies OfferedTopologies { get => _topologies; set => _topologies = value; }

        /// <summary>How room members connect: the one <see cref="OfferedTopologies"/> names, or the choice made when it offers both.</summary>
        public RoomTopology Topology
        {
            get => _topologies switch { Topologies.HostAndClients => RoomTopology.HostAndClients, Topologies.PeerToPeer => RoomTopology.Peers, _ => _roomTopology };
            set => _roomTopology = value;
        }

        private bool OffersHostAndClients { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _topologies != Topologies.PeerToPeer; }

        private void Awake()    => _bornWithSandbox = Network.Sandboxes.Count > 0;
        private void OnEnable() => _enabled.Add(this);

        private void OnDisable()
        {
            _enabled.Remove(this);
            if (_enabled.Count == 0)
                TopRightBottom = 0f;
        }

        private void OnDestroy()
        {
            foreach (RoomServiceClient member in _joining)
                member.Leave();
            _joining.Clear();
            if (_normal != null)
            {
                Destroy(_normal);
                Destroy(_hover);
                Destroy(_selected);
            }
        }

        private void Start()
        {
            // A scene a running sandbox loaded starts nothing more, even if that sandbox shuts down before Start runs.
            if (_bornWithSandbox || Network.Sandboxes.Count > 0)
                return;
            if (Application.isBatchMode && _serverInBatchMode && OffersHostAndClients)
            {
                Application.targetFrameRate = _batchModeFrameRate;
                StartServer();
                return;
            }

            switch (_autoStart)
            {
                case AutoStartMode.Host:
                    StartHost();
                    break;
                case AutoStartMode.Server:
                    StartServer();
                    break;
                case AutoStartMode.Client:
                    StartClient();
                    break;
                case AutoStartMode.HostAndClients:
                    StartWithClients(host: true);
                    break;
                case AutoStartMode.ServerAndClients:
                    StartWithClients(host: false);
                    break;
            }
        }

        public NetworkSandbox StartHost()   => Started(Begin(Launch(NetworkStartMode.Host, _port, Transport())));
        public NetworkSandbox StartServer() => Started(Begin(Launch(NetworkStartMode.Server, _port, Transport())));

        /// <summary>A client that dials this starter's address; the server gives it its peer id.</summary>
        public NetworkSandbox StartClient()
        {
            var client = Begin(Launch(NetworkStartMode.Client, 0, Transport()));
            Dial(client);
            return Started(client);
        }

        /// <summary>An offline sandbox with a local player and no transport.</summary>
        public NetworkSandbox StartSinglePlayer() => Started(Begin(Launch(NetworkStartMode.SinglePlayer, 0, null)));

        /// <summary>A sandbox that plays the recording at <paramref name="path"/>, by default the latest in
        /// <see cref="Network.ReplaysFolder"/>. Null when there is none, or it cannot be played (logged).</summary>
        public NetworkSandbox StartReplay(string path = null)
        {
            path ??= Network.LatestReplay();
            if (path == null)
            {
                NetickLogger.LogWarning($"[Netick] No recording in '{Network.ReplaysFolder}'. Turn on Record Replay On Start in the settings, or call Recorder.Start(file: Network.NewReplayPath()).");
                return null;
            }

            SandboxLaunchData launch  = Launch(NetworkStartMode.Replay, 0, null);
            NetworkSandbox    sandbox = Network.StartAsReplay(path, launch.Prefabs, launch.Config, launch.SandboxPrefab);
            return sandbox != null ? Started(sandbox) : null;
        }

        /// <summary>A host or server, then as many clients as the starter is set to.</summary>
        public void StartWithClients(bool host)
        {
            if (host)
                StartHost();
            else
                StartServer();
            for (int i = 0; i < _autoClients; i++)
                StartClient();
        }

        /// <summary>A new member of <see cref="RoomName"/> on <see cref="RoomServiceAddress"/>. Its sandbox starts once
        /// the room takes it in (<see cref="SandboxStarted"/>): the room's owner as the host, every other member as its
        /// client, or with <see cref="RoomTopology.Peers"/> every member as a peer. Each member's peer id is its id in the
        /// room. In the editor, runs the room service when it is on this machine and none answers.</summary>
        public RoomServiceClient JoinRoom()
        {
            if (Application.isEditor)
                RunLocalRoomService();
            RoomServiceClient member = RoomServiceClient.Join(_roomService, _roomName, $"Member {_members++}");
            _joining.Add(member);
            return member;
        }

        /// <summary>A member quits: its sandbox stops, closing its connections, and it leaves its room, which makes
        /// another member the room's owner at once if this one owned it.</summary>
        public void LeaveRoom(NetworkSandbox s)
        {
            s.Shutdown();
            RoomOf(s)?.Leave();
        }

        /// <summary>A member's process dies: its connections and its place in the room go silent, so the other members
        /// find out when their connections to it time out, and the room after its crash detection delay.</summary>
        public void Crash(NetworkSandbox s)
        {
            if (s.Transport is UdpTransport udp)
            {
                udp.Abandon();
                udp.Room?.Abandon();
            }

            s.Shutdown();
        }

        private static RoomServiceClient RoomOf(NetworkSandbox s) => s.Transport is UdpTransport { Room: { } room } ? room : null;

        // Members start in the order they joined.
        private void Update()
        {
            int waiting = 0;
            for (int i = 0; i < _joining.Count; i++)
            {
                RoomServiceClient member = _joining[i];
                if (!member.Joined.IsCompleted)
                    _joining[waiting++] = member;
                else if (member.Joined.IsCompletedSuccessfully)
                    StartMember(member);
                else
                {
                    if (member.Error != null)
                        NetickLogger.LogError($"[Netick] {member.Name} could not join room '{member.RoomName}': {member.Error}.");
                    member.Leave();
                }
            }

            _joining.RemoveRange(waiting, _joining.Count - waiting);
        }

        private void StartMember(RoomServiceClient member)
        {
            bool             peers = Topology == RoomTopology.Peers;
            bool             owner = member.TryGetOwner(out uint ownerId) && ownerId == member.MemberId;
            NetworkStartMode mode  = peers ? NetworkStartMode.Peer : owner ? NetworkStartMode.Host : NetworkStartMode.Client;
            var              udp   = _transport is UdpTransportProvider provider ? (UdpTransport)provider.MakeTransportInstance() : new UdpTransport();
            udp.Room = member;
            SandboxLaunchData launch = Launch(mode, member.Port, udp);
            launch.Name = member.Name;
            // A member that may become host keeps its room id as its peer id; without migration a host-client host gives them.
            NetickConfig config   = Config;
            int          maxPeers = config != null ? config.MaxPeers : 65;
            if (peers || (config != null && config.HostMigration))
            {
                if (member.MemberId >= (uint)maxPeers)
                {
                    NetickLogger.LogError($"[Netick] {member.Name} has id {member.MemberId} in room '{member.RoomName}', beyond Max Peers ({maxPeers}). Use a new room.");
                    member.Leave();
                    return;
                }

                launch.LocalPeer = new NetworkPlayerId((int)member.MemberId);
            }

            NetworkSandbox sandbox = Begin(launch);
            _leaveRoom                              ??= s => RoomOf(s)?.Leave();
            _sessionOver                            ??= (s, _) => LeaveRoom(s);
            sandbox.Events.OnShutdown               += _leaveRoom;
            sandbox.Events.OnDisconnectedFromServer += _sessionOver;
            Started(sandbox);
        }

        private void RunLocalRoomService()
        {
            int    colon = _roomService.LastIndexOf(':');
            string host  = colon > 0 ? _roomService.Substring(0, colon) : _roomService;
            int    port  = colon > 0 && int.TryParse(_roomService.Substring(colon + 1), out int p) ? p : RoomService.DefaultPort;
            if (host != "localhost" && !(System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip)))
                return;
            try
            {
                Network.RunRoomService(port);
            }
            catch (System.Net.Sockets.SocketException)
            {
            }
        }

        private void Dial(NetworkSandbox client)
        {
            client.Connect(_address, _port);
            _dialFailed ??= (s, _) => StopDialing(s);
            if (_dialing.Add(client))
                client.Events.OnConnectFailed += _dialFailed;
        }

        private void StopDialing(NetworkSandbox client)
        {
            if (_dialing.Remove(client) && client.Events != null)
                client.Events.OnConnectFailed -= _dialFailed;
        }

        /// <summary>The config sandboxes start from: the starter's, else the project's; null without either.</summary>
        private NetickConfig Config => _config != null ? _config : NetickConfig.Default;

        private SandboxLaunchData Launch(NetworkStartMode mode, int port, INetworkTransport transport)
        {
            NetickConfig config = Config;
            if (mode == NetworkStartMode.Client && PredictClients is { } predict && (config == null || config.Predict != predict))
            {
                config         = config != null ? Instantiate(config) : ScriptableObject.CreateInstance<NetickConfig>();   // Begin drops it
                config.Predict = predict;
            }

            var prefabs = _prefabs.Count > 0 ? _prefabs : null;
            return new SandboxLaunchData { Mode = mode, Transport = transport, Port = port, Config = config, Prefabs = prefabs, SandboxPrefab = _sandboxPrefab };
        }

        // The sandbox copies its config as it starts, so a copy Launch made for it goes.
        private NetworkSandbox Begin(SandboxLaunchData launch)
        {
            try
            {
                return Network.Start(launch);
            }
            finally
            {
                if (launch.Config != null && launch.Config != Config)
                {
                    if (Application.isPlaying)
                        Destroy(launch.Config);
                    else
                        DestroyImmediate(launch.Config);
                }
            }
        }

        private NetworkSandbox Started(NetworkSandbox sandbox)
        {
            SandboxStarted?.Invoke(sandbox);
            return sandbox;
        }

        private INetworkTransport Transport() => _transport != null ? _transport.MakeTransportInstance() : new LoopbackTransport();

        private bool HasServer()
        {
            foreach (var s in Network.Sandboxes)
                if (s.IsServer)
                    return true;
            return false;
        }

        // What runs is taken where the layout is measured, and a press that starts or stops a sandbox ends the pass
        // (Done), so no event draws controls the layout did not measure.
        private void OnGUI()
        {
            if (_enabled.Count == 0 || _enabled[0] != this)
                return;
            if (_button == null)
                MakeStyles();
            if (Event.current.type == EventType.Layout)
                TakeRows();
            bool idle = _rows.Count == 0 && !_inRoom;
            if (idle)
                TopRightBottom = 0f;
            GUILayout.BeginArea(new Rect(idle ? Margin : Screen.width - Margin - Column, Top, Column, Screen.height - Top));
            if (idle)
                StartPanel();
            else
            {
                GUILayout.BeginVertical();
                RunningPanel();
                GUILayout.EndVertical();
                if (Event.current.type == EventType.Repaint)
                    TopRightBottom = Top + GUILayoutUtility.GetLastRect().yMax + 8f;
            }

            GUILayout.EndArea();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Done() => GUIUtility.ExitGUI();

        // A choice that changes what the panel draws ends the pass too.
        private static void Choose<T>(ref T choice, T value) where T : struct, Enum
        {
            if (EqualityComparer<T>.Default.Equals(choice, value))
                return;
            choice = value;
            Done();
        }

        private void TakeRows()
        {
            if (_dialing.Count > 0)
                _dialing.RemoveWhere(static s => !s.IsRunning);
            if (!_rooms)
                _tab = PanelTab.Start;
            _rows.Clear();
            _rows.AddRange(Network.Sandboxes);
            _clients = false;
            _inRoom  = _joining.Count > 0;
            foreach (var s in _rows)
            {
                if (RoomOf(s) != null)
                    _inRoom = true;
                else if (s.StartMode is NetworkStartMode.Host or NetworkStartMode.Server or NetworkStartMode.Client)
                    _clients = true;
            }

            if (_rowText.Count == _rows.Count && _focusShown == Network.Focused && Time.unscaledTime < _nextText)
                return;
            (_nextText, _focusShown) = (Time.unscaledTime + 0.25f, Network.Focused);
            _rowText.Clear();
            foreach (var s in _rows)
                _rowText.Add(Describe(s));
        }

        private (string head, string stats) Describe(NetworkSandbox s)
        {
            string role = RoomOf(s) == null ? "" : s.IsMigratingHost ? " (migrating)" : s.IsSessionHost ? " (host)" : s.IsClient ? " (client)" : " (peer)";
            string rtt  = "";
            if (s.IsClient)
            {
                s.GetConnections(_links);
                rtt = _links.Count > 0 ? $"  ·  {s.GetStats(_links[0].Item1).RttMs:0} ms" : "";
            }

            string scene = s.Scene.IsValid() ? s.Scene.name : "-";
            return ($"{(Network.Focused == s ? "▶ " : "")}{s.Name}{role}",
                    $"{scene}{(s.IsSceneLoading ? " (loading)" : "")}  ·  {s.ConnectionCount} conn  ·  {s.ObjectCount} obj{rtt}");
        }

        private void StartPanel()
        {
            if (_rooms)
            {
                using (new GUILayout.HorizontalScope())
                {
                    float half = (Column - 3f) / 2f;
                    if (Pair(Tabs[0], _tab == PanelTab.Start, half))
                        Choose(ref _tab, PanelTab.Start);
                    GUILayout.Space(3f);
                    if (Pair(Tabs[1], _tab == PanelTab.Rooms, half))
                        Choose(ref _tab, PanelTab.Rooms);
                }

                GUILayout.Space(Gap);
            }

            if (_tab == PanelTab.Rooms)
            {
                RoomFields();
                return;
            }

            if (_labelsFor != _autoClients)
            {
                _labelsFor   = _autoClients;
                _withClients = _autoClients == 1 ? "1 Client" : $"{_autoClients} Clients";
            }

            if (OffersHostAndClients)
            {
                if (Button("Start Host"))
                {
                    StartHost();
                    Done();
                }

                if (Button("Start Server"))
                {
                    StartServer();
                    Done();
                }

                if (Button("Start Client"))
                {
                    StartClient();
                    Done();
                }

                if (Button($"Host + {_withClients}"))
                {
                    StartWithClients(host: true);
                    Done();
                }

                if (Button($"Server + {_withClients}"))
                {
                    StartWithClients(host: false);
                    Done();
                }
            }

            if (Button("Start Single Player"))
            {
                StartSinglePlayer();
                Done();
            }

            if (Button("Play Latest Replay"))
            {
                StartReplay();
                Done();
            }

            AddressFields();
        }

        private void RunningPanel()
        {
            for (int i = 0; i < _rows.Count && i < _rowText.Count; i++)
                SandboxRow(_rows[i], _rowText[i]);
            if (_clients && OffersHostAndClients && Button("Add Client"))
            {
                StartClient();
                Done();
            }

            if (_inRoom)
                JoinButton();
        }

        private void SandboxRow(NetworkSandbox s, (string head, string stats) text)
        {
            RoomServiceClient room = RoomOf(s);
            GUILayout.Label(text.head, _label);
            GUILayout.Label(text.stats, _small);
            using (new GUILayout.HorizontalScope())
            {
                if (room == null && s.StartMode == NetworkStartMode.Client)
                {
                    ConnectButton(s);
                    GUILayout.Space(3f);
                }

                GUI.enabled = Network.Focused != s;
                if (Button("Focus"))
                    Network.Focus(s);
                GUI.enabled = true;
                GUILayout.Space(3f);
                if (room == null)
                {
                    if (Button("Stop"))
                    {
                        s.Shutdown();
                        Done();
                    }
                }
                else
                {
                    if (Button("Leave"))
                    {
                        LeaveRoom(s);
                        Done();
                    }

                    GUILayout.Space(3f);
                    if (Button("Crash"))
                    {
                        Crash(s);
                        Done();
                    }
                }
            }

            GUILayout.Space(Gap);
        }

        private void AddressFields()
        {
            if (_portText == null || _portShown != _port)
            {
                _portShown = _port;
                _portText  = _port.ToString();
            }

            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label("Address", _label, GUILayout.Width(55f), GUILayout.Height(Row));
                _address = GUILayout.TextField(_address, _field, GUILayout.Height(Row));
            }

            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label("Port", _label, GUILayout.Width(55f), GUILayout.Height(Row));
                _portText = GUILayout.TextField(_portText, 5, _field, GUILayout.Height(Row));
                if (int.TryParse(_portText, out int port) && port is > 0 and <= 65535)
                    _port = _portShown = port;
            }
        }

        private void RoomFields()
        {
            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label("Room", _label, GUILayout.Width(55f), GUILayout.Height(Row));
                _roomName = GUILayout.TextField(_roomName, 64, _field, GUILayout.Height(Row));
            }

            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label("Service", _label, GUILayout.Width(55f), GUILayout.Height(Row));
                _roomService = GUILayout.TextField(_roomService, _field, GUILayout.Height(Row));
            }

            if (_topologies == Topologies.Both)
            {
                using (new GUILayout.HorizontalScope())
                {
                    float half = (Column - 3f) / 2f;
                    if (Pair(RoomTopologies[0], _roomTopology == RoomTopology.HostAndClients, half))
                        Choose(ref _roomTopology, RoomTopology.HostAndClients);
                    GUILayout.Space(3f);
                    if (Pair(RoomTopologies[1], _roomTopology == RoomTopology.Peers, half))
                        Choose(ref _roomTopology, RoomTopology.Peers);
                }
            }

            JoinButton();
            NetickConfig config = Config;
            if (Topology == RoomTopology.HostAndClients && config != null && !config.HostMigration)
                GUILayout.Label("Host Migration is off in the Netick Config: the host leaving ends the session.", _small);
        }

        private void JoinButton()
        {
            GUI.enabled = _roomName.Length > 0;
            if (Button(_joining.Count > 0 ? $"Join Room ({_joining.Count} joining)" : "Join Room"))
            {
                JoinRoom();
                Done();
            }

            GUI.enabled = true;
        }

        private void ConnectButton(NetworkSandbox s)
        {
            if (_dialing.Contains(s) && (s.IsConnected || !s.IsRunning))
                StopDialing(s);
            if (s.IsLeaving)
            {
                GUI.enabled = false;
                Button("Leaving");
                GUI.enabled = true;
            }
            else if (s.IsConnected || s.IsReconnecting)
            {
                if (Button("Disconnect"))
                    s.Leave();
            }
            else if (_dialing.Contains(s))
            {
                GUI.enabled = false;
                Button("Connecting");
                GUI.enabled = true;
            }
            else if (Button("Connect"))
                Dial(s);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Button(string text) => GUILayout.Button(text, _button, GUILayout.Height(Row));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Pair(string text, bool chosen, float width) => GUILayout.Button(text, chosen ? _chosen : _button, GUILayout.Width(width), GUILayout.Height(Row));

        // Flat dark grey buttons, darker under the mouse, white text that greys while pressed.
        private void MakeStyles()
        {
            (_normal, _hover, _selected) = (Solid(new Color(0.2f, 0.2f, 0.2f)), Solid(new Color(0.1f, 0.1f, 0.1f)), Solid(new Color(0.38f, 0.38f, 0.38f)));
            _button                      = new GUIStyle(GUI.skin.button)
            {
                normal = { background = _normal, textColor = Color.white },
                hover  = { background = _hover, textColor = Color.white },
                active = { background = _hover, textColor = Color.gray },
                border = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, (int)Gap)
            };
            _chosen                      = new GUIStyle(_button) { normal = { background = _selected, textColor = Color.white }, hover = { background = _selected, textColor = Color.white } };
            _label                       = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = false, margin = new RectOffset(0, 0, 0, 0) };
            _small                       = new GUIStyle(_label) { fontSize = 10, wordWrap = true, margin = new RectOffset(0, 0, 0, (int)Gap) };
            _field                       = new GUIStyle(GUI.skin.textField) { margin = new RectOffset(0, 0, 0, (int)Gap) };
        }

        private static Texture2D Solid(Color color)
        {
            var texture = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            texture.SetPixel(0, 0, color);
            texture.Apply();
            return texture;
        }
    }
}
