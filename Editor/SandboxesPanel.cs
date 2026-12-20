using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Netick;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    internal sealed class SandboxesPanel
    {
        private const float RttGood = 80f, RttFair = 150f;   // milliseconds

        private readonly List<NetworkSandbox>                    _snapshot = new();
        private readonly List<(NetworkPlayerId peer, long slot)> _conns    = new();

        private static bool  Dark  => EditorGUIUtility.isProSkin;
        private static Color Track => Dark ? new Color(0.30f, 0.30f, 0.30f) : new Color(0.90f, 0.90f, 0.90f);
        private static Color Role  => Dark ? new Color(0.42f, 0.42f, 0.42f) : new Color(0.55f, 0.55f, 0.55f);

        private static readonly Color Green = new(0.30f, 0.78f, 0.42f), Yellow = new(0.95f, 0.78f, 0.25f), Red = new(0.92f, 0.36f, 0.32f);
        private static readonly Color Grey  = new(0.55f, 0.55f, 0.55f);

        private static GUIStyle _badge, _small, _name, _icon, _status, _empty;

        private static GUIStyle Empty => _empty ??= new GUIStyle(EditorStyles.centeredGreyMiniLabel) { fontSize = 12 };

        private static GUIStyle Badge => _badge ??= new GUIStyle(EditorStyles.miniBoldLabel) { alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
        private static GUIStyle Small => _small ??= new GUIStyle(EditorStyles.miniLabel) { richText = true };
        private static GUIStyle Name  => _name ??= new GUIStyle(EditorStyles.boldLabel) { fontSize = 13 };
        private static GUIStyle Icon  => _icon ??= new GUIStyle(EditorStyles.miniButton) { padding = new RectOffset(2, 2, 2, 2), fixedHeight = 20f };

        private static GUIStyle Status => _status ??= new GUIStyle(EditorStyles.miniLabel)
        {
            alignment   = TextAnchor.MiddleLeft,
            fixedHeight = Icon.fixedHeight,
            margin      = new RectOffset(EditorStyles.miniLabel.margin.left, EditorStyles.miniLabel.margin.right, Icon.margin.top, Icon.margin.bottom)
        };

        private static void Fill(Rect r, Color c, float radius)
        {
            if (r.width > 0f)
                GUI.DrawTexture(r, EditorGUIUtility.whiteTexture, ScaleMode.StretchToFill, true, 0f, c * GUI.color, 0f, Mathf.Min(radius, r.width * 0.5f, r.height * 0.5f));
        }

        // The window lays out as the Inspector does, which hangs a foldout's arrow left of its rect, over
        // the card's edge. Drawn without that, it sits inside.
        private static bool FoldInside(Rect r, bool open, string title)
        {
            bool was = EditorGUIUtility.hierarchyMode;
            EditorGUIUtility.hierarchyMode = false;
            open                           = EditorGUI.Foldout(r, open, title, true);
            EditorGUIUtility.hierarchyMode = was;
            return open;
        }

        internal void Draw(EditorWindow host)
        {
            var list = Network.Sandboxes;
            DrawStartConditions(host);
            DrawRoomService(host);

            if (list.Count == 0)
            {
                _folds.Clear();
                EditorGUILayout.Space(12f);
                GUILayout.Label(Application.isPlaying ? "No sandbox is running." : "No sandbox is running. Enter Play Mode and start one.", Empty);
                return;
            }

            DrawSummary(list);
            // A copy: a button below may shut one down.
            _snapshot.Clear();
            for (int i = 0; i < list.Count; i++)
                _snapshot.Add(list[i]);
            foreach (NetworkSandbox s in _snapshot)
                if (s != null && s.IsRunning)
                    DrawCard(s);
        }

        private const string StartHelp = "The network conditions a sandbox started in the editor simulates on its connections, both ways, whatever its " +
                                         "transport: every client and peer, and servers and hosts too if ticked. A sandbox given conditions of its " +
                                         "own (SandboxLaunchData.NetworkConditions) keeps those. Each sandbox takes a copy when it starts; change a " +
                                         "running one's in its card.";

        private static void DrawStartConditions(EditorWindow host)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                NetworkConditions c   = StartConditions.Conditions;
                bool              was = EditorGUIUtility.hierarchyMode;
                EditorGUIUtility.hierarchyMode = false;
                bool open = NetickEditorGUI.Section("SandboxesStartConditions", $"Network Conditions at Start: {NetworkConditionsGUI.Describe(c)}", false);
                EditorGUIUtility.hierarchyMode = was;
                if (!open)
                    return;
                NetickEditorGUI.Label(host, "Applies to", StartConditions.Servers ? "every sandbox" : "clients and peers", StartHelp);
                EditorGUI.BeginChangeCheck();
                NetworkConditionsGUI.Draw(host, c);
                StartConditions.Servers = NetickEditorGUI.Toggle(host, "Servers And Hosts Too", StartConditions.Servers,
                                                                 "A server or host simulating as well makes each of its connections pay twice, once at each end.");
                if (EditorGUI.EndChangeCheck())
                    StartConditions.Save();
            }
        }

        private const string RoomServiceHelp = "A room service keeps rooms of members, one of them the room's owner, as a Steam or Epic lobby does. A UDP transport " +
                                               "given a room (UdpTransport.Room) follows the room's owner as the session's host, so a room tries host " +
                                               "migration: the Game Starter's Join Room adds members. The editor runs the service when a member joins " +
                                               "one on this machine, or here; builds and other machines need it running outside the editor.";

        private static readonly string[]     Promotions = { "Oldest", "Random" };
        private static readonly List<string> _roomLog   = new();

        private static void DrawRoomService(EditorWindow host)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                RoomService service = Network.RoomService;
                bool        was     = EditorGUIUtility.hierarchyMode;
                EditorGUIUtility.hierarchyMode = false;
                bool open = NetickEditorGUI.Section("SandboxesRoomService", service != null ? $"Room Service: in the editor, port {service.Port}" : "Room Service", false);
                EditorGUIUtility.hierarchyMode = was;
                if (!open)
                    return;
                NetickEditorGUI.Label(host, "Runs", service != null ? "in the editor" : "not in the editor", RoomServiceHelp);
                EditorGUI.BeginChangeCheck();
                EditorRoomService.Port                = EditorGUILayout.IntField(new GUIContent("Port", "The port members reach the service on."), EditorRoomService.Port);
                EditorRoomService.Promotion           = (RoomPromotion)NetickEditorGUI.Popup(host, "Promotion", (int)EditorRoomService.Promotion, Promotions,
                                                                                   "The member that becomes the room's owner once the room's owner is gone: the oldest, or one at random.");
                EditorRoomService.ServiceDelaySeconds = NetickEditorGUI.Slider(host, "Service Delay", EditorRoomService.ServiceDelaySeconds, 0f, 2f,
                                                                               "Seconds before members hear of a change, as a platform's lobby service takes.");
                EditorRoomService.DetectSeconds       = NetickEditorGUI.Slider(host, "Crash Detection", EditorRoomService.DetectSeconds, 0.5f, 30f,
                                                                         "Seconds the service waits to hear from a member before it takes it as gone. A member that leaves is gone at once.");
                if (EditorGUI.EndChangeCheck())
                    EditorRoomService.Save();

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    if (service == null && GUILayout.Button("Run in the Editor", EditorStyles.miniButton, GUILayout.Width(130f)))
                        EditorRoomService.TryRun(EditorRoomService.Port);
                    if (service != null && GUILayout.Button("Stop", EditorStyles.miniButton, GUILayout.Width(130f)))
                        Network.StopRoomService();
                    if (GUILayout.Button(new GUIContent("Run Outside the Editor", "Build the service as a .NET console app, on first use, and run it in a window of its own."),
                                         EditorStyles.miniButton, GUILayout.Width(150f)))
                    {
                        EditorRoomService.RunOutside();
                        GUIUtility.ExitGUI();
                    }
                }

                if (service == null)
                    return;
                foreach (RoomServiceRoom room in service.GetRooms())
                {
                    var members = new System.Text.StringBuilder();
                    foreach (RoomMember m in room.Members)
                        members.Append(members.Length > 0 ? ", " : "").Append(m.Name).Append(room.HasOwner && m.Id == room.Owner ? " (owner)" : "")
                               .Append(m.Silent ? " (silent)" : "");
                    EditorGUILayout.LabelField(room.Name, members.ToString(), Small);
                }

                service.GetLog(_roomLog);
                for (int i = Mathf.Max(0, _roomLog.Count - 6); i < _roomLog.Count; i++)
                    GUILayout.Label(_roomLog[i], Small);
            }
        }

        private static void DrawSummary(IReadOnlyList<NetworkSandbox> list)
        {
            int   players = 0;
            float traffic = 0f;
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].IsRunning)
                {
                    players = Mathf.Max(players, list[i].PlayerCount);
                    traffic += list[i].InKBps + list[i].OutKBps;
                }

            EditorGUILayout.Space(4f);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label($"{list.Count} sandbox{(list.Count == 1 ? "" : "es")}  ·  {players} player{(players == 1 ? "" : "s")}  ·  {traffic:F1} KB/s in all",
                                EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(new GUIContent("Shutdown All", "Stop every sandbox."), EditorStyles.miniButton, GUILayout.Width(90f)))
                {
                    Network.Shutdown();
                    GUIUtility.ExitGUI();
                }
            }
        }

        private void DrawCard(NetworkSandbox s)
        {
            EditorGUILayout.Space(4f);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Space(2f);
                bool open = IsOpen(s, "Card", true);
                if (!DrawHeader(s, ref open))
                    return;
                SetOpen(s, "Card", open);
                DrawSubtitle(s);
                if (open)
                {
                    EditorGUILayout.Space(2f);
                    if (Fold(s, "Info", "Info", true))
                        using (new EditorGUI.IndentLevelScope())
                            DrawInfo(s);
                    DrawConnections(s);
                    DrawLog(s);
                    DrawFoldouts(s);
                }

                GUILayout.Space(2f);
            }
        }

        private readonly Dictionary<(NetworkSandbox, string), bool> _folds = new();

        private bool IsOpen(NetworkSandbox s, string part, bool byDefault) => _folds.TryGetValue((s, part), out bool open) ? open : byDefault;
        private void SetOpen(NetworkSandbox s, string part, bool open)     => _folds[(s, part)] = open;

        private bool Fold(NetworkSandbox s, string part, string title, bool byDefault)
        {
            Rect r = EditorGUILayout.GetControlRect();
            r.xMin += 4f;
            bool open = FoldInside(r, IsOpen(s, part, byDefault), title);
            SetOpen(s, part, open);
            return open;
        }

        private static string RoleName(NetworkSandbox s) => s.StartMode switch
        {
            NetworkStartMode.Server => "SERVER",
            NetworkStartMode.Host => "HOST",
            NetworkStartMode.Client => s.IsServer ? "HOST" : s.IsSpectator ? "SPECTATOR" : "CLIENT",
            NetworkStartMode.Peer => s.IsSessionHost ? "PEER · HOST" : "PEER",
            NetworkStartMode.SinglePlayer => "OFFLINE",
            _ => "REPLAY",
        };

        private static bool DrawHeader(NetworkSandbox s, ref bool open)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(4f);
                open = FoldInside(GUILayoutUtility.GetRect(14f, 18f, GUILayout.Width(14f)), open, "");
                var   badge = new GUIContent(RoleName(s));
                float width = Badge.CalcSize(badge).x + 12f;
                Rect  at    = GUILayoutUtility.GetRect(width, 18f, GUILayout.Width(width), GUILayout.Height(18f));
                at.y += 1f;
                Fill(at, Role, 3f);
                GUI.Label(at, badge, Badge);
                GUILayout.Space(4f);
                GUILayout.Label(s.Name, Name, GUILayout.MinWidth(40f));
                GUILayout.FlexibleSpace();

                (string state, Color dot) = State(s);
                Rect mark = GUILayoutUtility.GetRect(8f, Status.fixedHeight, Status, GUILayout.Width(8f));
                Fill(new Rect(mark.x, mark.center.y - 4f, 8f, 8f), dot, 4f);
                GUILayout.Label(state, Status, GUILayout.ExpandWidth(false));
                GUILayout.Space(6f);

                bool focused = Network.Focused == s;
                using (new EditorGUI.DisabledScope(focused))
                    if (GUILayout.Button(new GUIContent(EditorGUIUtility.IconContent("ViewToolZoom").image, focused ? "Focused" : "Focus: show this sandbox, give it local input, hide the others."),
                                         Icon, GUILayout.Width(26f)))
                    {
                        Network.Focus(s);
                        EditorApplication.RepaintHierarchyWindow();
                    }

                var eye = new GUIContent(EditorGUIUtility.IconContent(s.IsVisible ? "animationvisibilitytoggleon" : "animationvisibilitytoggleoff").image,
                                         s.IsVisible ? "Visible: hide it" : "Hidden: show it");
                if (GUILayout.Button(eye, Icon, GUILayout.Width(26f)))
                    s.IsVisible = !s.IsVisible;
                s.InputEnabled = GUILayout.Toggle(s.InputEnabled, new GUIContent("Input", "Sample local input for this sandbox."), Icon, GUILayout.Width(42f));
                if (GUILayout.Button(new GUIContent("×", "Shut this sandbox down."), Icon, GUILayout.Width(22f)))
                {
                    s.Shutdown();
                    GUIUtility.ExitGUI();   // the rest of this pass was laid out with it
                    return false;
                }
            }

            return true;
        }

        private static (string, Color) State(NetworkSandbox s)
        {
            if (s.IsLeaving)
                return ("leaving", Yellow);
            if (s.IsReconnecting)
                return ($"reconnecting, attempt {s.ReconnectAttempt}", Yellow);
            if (s.IsAwaitingSession)
                return ("not connected", Grey);
            if (s.IsReplaySandbox)
                return ("playing back", Grey);
            if (s.StartMode == NetworkStartMode.SinglePlayer)
                return ("offline", Grey);
            if (s.IsServer)
                return s.ConnectionCount > 0 ? ($"{s.ConnectionCount} connection{(s.ConnectionCount == 1 ? "" : "s")}", Green) : ("listening", Grey);
            if (s.IsConnected)
                return ("connected", Green);
            return ("not connected", Grey);
        }

        private static void DrawSubtitle(NetworkSandbox s)
        {
            string peer   = s.LocalPeer.IsValid ? $"peer {s.LocalPeer}" : "no peer id yet";
            string scene  = s.Scene.IsValid() && !string.IsNullOrEmpty(s.Scene.name) ? s.Scene.name : "no scene";
            string role   = s.IsSessionHost ? "session host" : "follows the session host";
            string extras = $"{(s.Scenes.Count > 1 ? $" +{s.Scenes.Count - 1} additive" : "")}{(s.IsSceneLoading ? ", loading" : "")}";
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(16f);
                GUILayout.Label($"{peer}{(s.IsPrimary ? "  ·  primary" : "")}  ·  {scene}{extras} ({role})", Small);
            }
        }

        private static void DrawInfo(NetworkSandbox s)
        {
            EditorGUILayout.LabelField("Mode", $"{s.Mode}{(s.IsPrimary ? "   (primary)" : "")}");
            EditorGUILayout.LabelField("Player Id", s.LocalPeer.IsValid ? s.LocalPeer.ToString() : "waiting for one");
            EditorGUILayout.LabelField("Port", s.Port.ToString());
            EditorGUILayout.LabelField("In (incoming stream)", $"{s.InKBps:F1} KB/s");
            EditorGUILayout.LabelField("Out (outgoing stream)", $"{s.OutKBps:F1} KB/s");
            EditorGUILayout.LabelField("Connections", s.ConnectionCount.ToString());
            EditorGUILayout.LabelField("Players", s.PlayerCount.ToString());
            if (!s.IsSessionHost && s.IsConnected)
            {
                EditorGUILayout.LabelField("RTT", $"{s.RTT * 1000.0:F0} ms");
                EditorGUILayout.LabelField("Packet Loss", $"{s.InPacketLoss * 100f:F0}% in, {s.OutPacketLoss * 100f:F0}% out");
            }

            if (s.HasPrediction && s.World.TryGetClock(out NetickClock clock))
                EditorGUILayout.LabelField("Predicting", s.IsPredicting ? $"{clock.LeadTicks} ticks ahead" : "no recent server state");
            EditorGUILayout.LabelField("Is Recording", (s.Recorder != null && s.Recorder.IsRecording).ToString());
        }

        private static Color Quality(float rttMs) => rttMs < RttGood ? Green : rttMs < RttFair ? Yellow : Red;

        private void DrawConnections(NetworkSandbox s)
        {
            s.GetConnections(_conns);
            if (_conns.Count == 0 || !Fold(s, "Connections", $"Connections ({_conns.Count})", false))
                return;
            float msPerTick = 1000f / s.TickRate, kbPerTick = s.TickRate / 1024f;
            foreach (var (peer, slot) in _conns)
            {
                NetickConnectionStats st  = s.World.ConnectionStats(slot);
                float                 rtt = st.RttTicks * msPerTick;
                Rect                  row = GUILayoutUtility.GetRect(0f, 18f, GUILayout.ExpandWidth(true));
                row.xMin += 18f;
                Fill(new Rect(row.x, row.y + 5f, 8f, 8f), Quality(rtt), 4f);
                Rect track = new(row.x + 150f, row.y + 6f, Mathf.Min(70f, row.width * 0.2f), 6f);
                Fill(track, Track, 3f);
                Fill(new Rect(track.x, track.y, track.width * Mathf.Clamp01(rtt / 250f), track.height), Quality(rtt), 3f);

                GUI.Label(new Rect(row.x + 14f, row.y, 60f, row.height), $"peer {peer}", EditorStyles.miniLabel);
                GUI.Label(new Rect(row.x + 70f, row.y, 80f, row.height), $"{rtt:F0} ±{st.RttJitterTicks * msPerTick:F0} ms", EditorStyles.miniLabel);
                float rest    = row.x + 150f + Mathf.Min(70f, row.width * 0.2f) + 8f;
                float actions = s.IsSessionHost ? 2f * ActionWidth + 4f : ActionWidth;
                GUI.Label(new Rect(rest, row.y, Mathf.Max(0f, row.xMax - actions - 6f - rest), row.height),
                          $"loss {st.InLoss * 100f:F0}% / {st.OutLoss * 100f:F0}%    in {st.AvgBytesInPerTick * kbPerTick:F1} · out {st.AvgBytesOutPerTick * kbPerTick:F1} KB/s",
                          EditorStyles.miniLabel);
                if (DrawActions(s, peer, new Rect(row.xMax - actions, row.y + 1f, actions, 16f)))
                    GUIUtility.ExitGUI();   // the connections this pass laid out have changed
            }
        }

        private const float ActionWidth = 40f;

        private static readonly GUIContent DropButton = new("Drop", "Close this connection without a goodbye, as one that dropped: both ends " +
                                                                    "report Lost, and a client set to reconnect dials again.");
        private static readonly GUIContent KickButton = new("Kick", "Remove this peer from the session: every member closes its connection to " +
                                                                    "it, and it reports Kicked.");

        private static bool DrawActions(NetworkSandbox s, NetworkPlayerId peer, Rect at)
        {
            var drop = new Rect(at.xMax - ActionWidth, at.y, ActionWidth, at.height);
            if (s.IsSessionHost && GUI.Button(new Rect(drop.x - 4f - ActionWidth, at.y, ActionWidth, at.height), KickButton, EditorStyles.miniButton))
                return s.Kick(peer);
            return GUI.Button(drop, DropButton, EditorStyles.miniButton) && s.DropConnection(peer);
        }

        private static GUIContent _info, _warning, _error;

        private static GUIContent IconOf(LogType type) => type switch
        {
            LogType.Log => _info ??= EditorGUIUtility.IconContent("console.infoicon.sml"),
            LogType.Warning => _warning ??= EditorGUIUtility.IconContent("console.warnicon.sml"),
            _ => _error ??= EditorGUIUtility.IconContent("console.erroricon.sml"),
        };

        private void DrawLog(NetworkSandbox s)
        {
            int count = s.LogLineCount, warnings = 0, errors = 0;
            if (count == 0)
                return;
            for (int i = 0; i < count; i++)
            {
                LogType type = s.LogLineAt(i).Type;
                if (type == LogType.Warning)
                    warnings++;
                else if (type != LogType.Log)
                    errors++;
            }

            string title = $"Log ({count}{(warnings > 0 ? $" · {warnings} warning{(warnings == 1 ? "" : "s")}" : "")}" +
                           $"{(errors > 0 ? $" · {errors} error{(errors == 1 ? "" : "s")}" : "")})";
            if (!Fold(s, "Log", title, false))
                return;
            for (int i = 0; i < count; i++)
            {
                NetworkSandbox.LogLine line = s.LogLineAt(i);
                if (line.Text == null)
                    continue;
                Rect                   row  = GUILayoutUtility.GetRect(0f, 16f, GUILayout.ExpandWidth(true));
                row.xMin += 18f;
                GUI.Label(new Rect(row.x, row.y, 16f, 16f), IconOf(line.Type));
                GUI.Label(new Rect(row.x + 18f, row.y, 52f, 16f), line.Time.ToString("HH:mm:ss"), EditorStyles.miniLabel);
                int end = line.Text.IndexOf('\n');
                GUI.Label(new Rect(row.x + 70f, row.y, Mathf.Max(0f, row.width - 70f), 16f),
                          new GUIContent(end < 0 ? line.Text : line.Text.Substring(0, end), line.Text), EditorStyles.miniLabel);
                if (Event.current.type == EventType.MouseDown && row.Contains(Event.current.mousePosition) && line.Context != null)
                {
                    Selection.activeObject = line.Context;
                    EditorGUIUtility.PingObject(line.Context);
                    Event.current.Use();
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Clear", EditorStyles.miniButton, GUILayout.Width(50f)))
                    s.ClearLogLines();
            }
        }

        private void DrawFoldouts(NetworkSandbox s)
        {
            if (Fold(s, "Details", "Details", false))
                using (new EditorGUI.IndentLevelScope())
                {
                    EditorGUILayout.LabelField("Tick", s.Tick.ToString());
                    EditorGUILayout.LabelField("Objects", s.ObjectCount.ToString());
                    EditorGUILayout.LabelField("Tick Time", $"{s.Monitor.TickTime.Average * 1000f:F2} ms");
                    DrawScenes(s);
                    DrawMigration(s);
                    DrawReplay(s);
                }

            NetworkConditions c = s.NetworkConditions;
            if (c != null && Fold(s, "Conditions", $"Network Conditions: {NetworkConditionsGUI.Describe(c)}", false))
                using (new EditorGUI.IndentLevelScope())
                    NetworkConditionsGUI.Draw(s, c);

            // Computed only while open: it scans the world's records.
            if (Fold(s, "Memory", "Memory", false))
                using (new EditorGUI.IndentLevelScope())
                    DrawMemory(s);
        }

        private static void DrawScenes(NetworkSandbox s)
        {
            string role = s.IsSessionHost ? "session host" : "follows the session host";
            EditorGUILayout.LabelField("Scene", $"{SceneLabel(s.Scene)}   ({role}{(s.IsSceneLoading ? ", loading" : "")})");
            var scenes = s.Scenes;
            for (int i = 1; i < scenes.Count; i++)
                EditorGUILayout.LabelField(i == 1 ? "Additive" : " ", SceneLabel(scenes[i]));
        }

        private static void DrawMigration(NetworkSandbox s)
        {
            if (s.IsSessionHost)
            {
                string text = s.MigrationSnapshotSeconds > 0f ? $"snapshots every {s.MigrationSnapshotSeconds:0.##} s" : "no snapshots";
                if (s.MigrationSnapshotFullBytes > 0)
                    text += $"   ({s.MigrationSnapshotBytes / 1024f:0.00} KB, whole {s.MigrationSnapshotFullBytes / 1024f:0.00} KB)";
                EditorGUILayout.LabelField(new GUIContent("Migration", "Snapshots this host sends so a successor recovers what it never received. " +
                                                                       "The sizes are the last one sent to a member holding the one before, and the last sent whole."),
                                           new GUIContent(text));
            }
            else
                EditorGUILayout.LabelField(new GUIContent("Migration", "Whether this member holds its host's latest snapshot, for taking over."),
                                           new GUIContent(s.HasMigrationSnapshot ? "host snapshot held" : "no host snapshot"));
        }

        private static void DrawReplay(NetworkSandbox s)
        {
            Recorder rec = s.Recorder;
            if (rec != null && rec.IsRecording)
            {
                string text = $"{rec.BufferedSeconds:0.0} s held";
                if (rec.FilePath != null)
                    text += $"   to {System.IO.Path.GetFileName(rec.FilePath)} ({Bytes((ulong)rec.FileBytes)})";
                EditorGUILayout.LabelField("Recording", text);
            }

            Replay replay = s.Replay;
            if (replay != null && replay.IsPlaying)
                EditorGUILayout.LabelField("Replay", $"{replay.Position:0.0} / {replay.Duration:0.0} s{(replay.Paused ? "   paused" : "")}");
        }

        private static string SceneLabel(UnityEngine.SceneManagement.Scene scene)
            => !scene.IsValid() ? "(none)" : string.IsNullOrEmpty(scene.name) ? "(unnamed)" : scene.name;

        private static void DrawMemory(NetworkSandbox s)
        {
            if (s.IsAwaitingSession)
            {
                EditorGUILayout.LabelField("Session", "not connected");
                return;
            }

            NetickMemoryInfo m = s.MemoryInfo();
            EditorGUILayout.LabelField("Total", Bytes(m.TotalBytes));
            EditorGUILayout.LabelField("Entities", $"{m.Entities}  (state owner of {m.StateOwned} / proxy {m.Proxies})");
            EditorGUILayout.LabelField("State", Bytes(m.StateBytes));
            EditorGUILayout.LabelField("History", Bytes(m.HistoryBytes));
            EditorGUILayout.LabelField("Metadata", Bytes(m.MetadataBytes));
            EditorGUILayout.LabelField("Pending events", m.PendingEvents.ToString());
            EditorGUILayout.LabelField("Event queue", Bytes(m.EventQueueBytes));
            EditorGUILayout.LabelField("Retained callback state", Bytes(m.EventStateBytes));
        }

        private static string Bytes(ulong b)
        {
            if (b >= 1024UL * 1024UL)
                return $"{b / (1024.0 * 1024.0):F1} MB";
            if (b >= 1024UL)
                return $"{b / 1024.0:F1} KB";
            return $"{b} B";
        }

        // A scene header row is named by its scene's handle; Unity 6.4 names rows by EntityId instead of an int.

#if UNITY_6000_4_OR_NEWER
        [InitializeOnLoadMethod]
        private static void HookHierarchy() => EditorApplication.hierarchyWindowItemByEntityIdOnGUI += (row, rect) => OnHierarchyItem(EntityId.ToULong(row), rect);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong HeaderRow(UnityEngine.SceneManagement.Scene scene) => scene.handle.GetRawData();
#else
        [InitializeOnLoadMethod]
        private static void HookHierarchy() => EditorApplication.hierarchyWindowItemOnGUI += (row, rect) => OnHierarchyItem(unchecked((ulong)row), rect);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong HeaderRow(UnityEngine.SceneManagement.Scene scene) => unchecked((ulong)scene.GetHashCode());
#endif

        private static void OnHierarchyItem(ulong row, Rect rect)
        {
            if (!Application.isPlaying || Network.Sandboxes.Count == 0)
                return;
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                if (HeaderRow(scene) != row)
                    continue;
                var sandbox = NetworkSandbox.FindSandboxOf(scene);
                if (sandbox == null)
                    return;
                var   style = sandbox.IsVisible ? EditorStyles.boldLabel : EditorStyles.miniLabel;
                var   label = new GUIContent(sandbox.Name);
                float w     = style.CalcSize(label).x + 4f;
                GUI.Label(new Rect(rect.xMax - w, rect.y, w, rect.height), label, style);
                return;
            }
        }
    }
}
