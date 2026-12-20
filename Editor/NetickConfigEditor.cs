using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Netick.Unity;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>The NetickConfig inspector: General, Interest Management, the sections packages add
    /// (<see cref="NetickConfigSection"/>), Host Migration, Full Game Replay, Advanced, and Misc with the prefab list and the
    /// script order; then what is wrong with the settings and what they add up to.</summary>
    [CustomEditor(typeof(NetickConfig))]
    public sealed class NetickConfigEditor : UnityEditor.Editor
    {
        private const string PrefabsHelp = "The network prefabs of your game, which a sandbox can spawn with NetworkInstantiate. Every peer must list the " +
                                           "same ones in the same order.\n\nIf a prefab is missing, check that it has a NetworkObject at its root.";
        private const string OrderHelp   = "The order Netick calls NetworkStart, NetworkFixedUpdate, NetworkRender and the other callbacks of different " +
                                         "behaviour types, from top to bottom. It follows Unity's script execution order (Project Settings > Script " +
                                         "Execution Order, or [DefaultExecutionOrder]), so a script's network callbacks run in the same order as its Update. " +
                                         "[ExecutionOrder], [ExecuteBefore] and [ExecuteAfter] on the class set it for network callbacks only, for example " +
                                         "[ExecuteBefore(typeof(WeaponController))] on a MovementController.";

        private const string ShowCellsHelp = "Draw one layer's cells around the Scene view's pivot, coloured by interest group so cells that share one " +
                                             "stand out, with each selected AreaOfInterest object's cell and group, and while playing every peer's areas. " +
                                             "Also under Tools > Netick > Show Interest Cells. A preference of this machine, not saved in the settings.";

        private static int                            _tab;
        private static int                            _orderRevision = -1;
        private static List<(string name, int order)> _order;
        private static List<NetickConfigSection>      _sections;
        private readonly List<string>                 _problems      = new();

        public override void OnInspectorGUI()
        {
            var settings = (NetickConfig)target;
            EditorGUILayout.HelpBox("Every peer of a session must start from the same settings and the same prefab list.", MessageType.Info);

            serializedObject.Update();
            bool   find    = settings.AutoGetPrefabs;
            string folders = string.Join("\n", settings.PrefabFolders ?? Array.Empty<string>());
            bool   playing = Application.isPlaying;

            if (NetickEditorGUI.Section("SettingsGeneral", "General"))
            {
                using (new EditorGUI.DisabledScope(playing))
                {
                    Field("TickRate", "Tick Rate");
                    var divisor = Find("SyncDivisor");
                    NetickEditorGUI.Field(target, divisor, "Sync Divisor",
                                          $"{divisor.tooltip}\n\nSend rate: {settings.TickRate / (float)Mathf.Max(1, divisor.intValue):0.##} updates per second.");
                    Field("MaxConnections", "Max Connections", NetickConfig.MaxConnectionsCap);
                    Field("MaxPeers", "Max Peers", NetickConfig.MaxPeersCap);
                    Field("MaxObjects", "Max Objects", NetickConfig.MaxObjectsCap);
                    Field("Authoritative", "Authoritative");
                    Field("Predict", "Predict");
                    Field("MaxPredictedTicks", "Max Predicted Ticks");
                    Field("PhysicsPrediction", "Physics Prediction");
                    Field("PhysicsType", "Physics Type");
                    Field("InvokeRenderInHeadless", "Invoke Render In Headless");
                    Field("InvokeDestroyOnShutdown", "Invoke Destroy On Shutdown");
                    Field("InvokeUpdate", "Invoke Update");
                    Field("RenderInvokeOrder", "Render Invoke Order");
                }

                Field("EnableLogging", "Enable Logging");
                Field("EnableProfiling", "Enable Profiling");
            }

            NetickEditorGUI.EndSection();

            if (NetickEditorGUI.Section("SettingsInterest", "Interest Management", false))
            {
                bool areas = settings.EnableAreaOfInterest;
                using (new EditorGUI.DisabledScope(playing))
                {
                    Field("CustomInterestGroupCount", "Custom Interest Group Count");
                    Field("PerPeerRates", "Per Peer Rates");
                    Field("EnableAreaOfInterest", "Area Of Interest");
                    using (new EditorGUI.DisabledScope(!areas))
                    {
                        Field("AoICellSizes", "AoI Cell Sizes");
                        Field("AoIWorldSize", "AoI World Size");
                        Field("FullRateDistance", "Full Rate Distance");
                        Field("MaxDivisor", "Max Divisor");
                    }
                }

                // A preference of this machine, drawn while editing and playing: never part of the asset.
                using (new EditorGUI.DisabledScope(!areas))
                {
                    bool show = NetickEditorGUI.Toggle(target, "Show Cells In Scene View", InterestSceneView.Enabled, ShowCellsHelp);
                    if (show != InterestSceneView.Enabled)
                        InterestSceneView.Enabled = show;
                    int layers = Mathf.Max(1, Find("AoICellSizes").arraySize);
                    if (show && layers > 1)
                    {
                        int layer = NetickEditorGUI.IntSlider(target, "Shown Layer", Mathf.Min(InterestSceneView.Layer, layers - 1), 0, layers - 1,
                                                              "Which layer's cells the Scene view shows.");
                        if (layer != InterestSceneView.Layer)
                            InterestSceneView.Layer = layer;
                    }
                }
            }

            NetickEditorGUI.EndSection();

            _sections ??= FindSections();
            foreach (NetickConfigSection section in _sections)
            {
                if (NetickEditorGUI.Section("Settings." + section.GetType().FullName, section.Title, false))
                    using (new EditorGUI.DisabledScope(playing))
                        section.Draw(serializedObject);
                NetickEditorGUI.EndSection();
            }

            if (NetickEditorGUI.Section("SettingsMigration", "Host Migration", false))
                using (new EditorGUI.DisabledScope(playing))
                {
                    Field("HostMigration", "Enable");
                    using (new EditorGUI.DisabledScope(!settings.HostMigration))
                    {
                        Field("MigrationSnapshotSeconds", "Snapshot Seconds");
                        Field("MigrationReconnectSeconds", "Reconnect Seconds");
                        Field("MigrationWaitSeconds", "Wait Seconds");
                    }
                }

            NetickEditorGUI.EndSection();

            if (NetickEditorGUI.Section("SettingsReplay", "Full Game Replay", false))
                using (new EditorGUI.DisabledScope(playing))
                {
                    Field("ReplayRecordOnStartup", "Record on Startup");
                    Field("ReplayFileCompression", "Compress Replay File");
                    Field("ReplayKeyframeInterval", "Keyframe Interval");
                    if (GUILayout.Button("Copy Replays Folder"))
                        EditorGUIUtility.systemCopyBuffer = Network.ReplaysFolder;
                }

            NetickEditorGUI.EndSection();

            if (NetickEditorGUI.Section("SettingsAdvanced", "Advanced"))
                using (new EditorGUI.DisabledScope(playing))
                {
                    Field("MaxAdditiveScenes", "Max Additive Scenes");
                    Field("MaxDatagramBytes", "Max Datagram Bytes", NetickConfig.MaxDatagramBytesCap);
                    Field("MaxStateBytesPerTick", "Max State Bytes Per Tick", NetickConfig.MaxStateBytesPerTickCap);
                    Field("MaxReliableMessageBytes", "Max Reliable Message Bytes", NetickConfig.MaxReliableMessageBytesCap);
                    Field("ReliableBufferBytes", "Reliable Buffer Bytes", NetickConfig.ReliableBufferBytesCap);
                    Field("MaxReliableFragmentsPerTick", "Max Reliable Fragments Per Tick", NetickConfig.MaxReliableFragmentsPerTickCap);
                    Field("ReliableStateOverflow", "Reliable State Overflow");
                    Field("StateAllocatorBlockSize", "State Allocator Block Size", NetickConfig.AllocatorBlockCap);
                    Field("MetaAllocatorBlockSize", "Meta Allocator Block Size", NetickConfig.AllocatorBlockCap);
                    Field("EnableMultithreading", "Enable Multithreading");
                    Field("InterpolateLocalRigidbodies", "Interpolate Local Rigidbodies");
                    Field("ExtraInterpolationDelay", "Extra Interpolation Delay");
                    Field("MaxInterpolationDelay", "Max Interpolation Delay");
                    Field("MaxAllowedTimestep", "Max Allowed Timestep");
                    Field("ReconnectAttempts", "Reconnect Attempts");
                    Field("ReconnectDelaySeconds", "Reconnect Delay");
                    Field("InputDelayMilliseconds", "Input Delay Milliseconds");
                    Field("ForwardInput", "Forward Input");
                    Field("LocalPlayers", "Local Players");
                    Field("IncludeInactiveObjects", "Include Inactive Objects");
                    Field("GameVersion", "Game Version");
                }

            NetickEditorGUI.EndSection();

            if (NetickEditorGUI.Section("SettingsMisc", "Misc"))
            {
                _tab = GUILayout.Toolbar(_tab, new[] { "Prefabs", "Script Order" });
                EditorGUILayout.Space(2f);
                if (_tab == 0)
                    DrawPrefabs(settings, find);
                else
                    DrawOrder();
            }

            NetickEditorGUI.EndSection();
            serializedObject.ApplyModifiedProperties();

            if (settings.AutoGetPrefabs && (!find || folders != string.Join("\n", settings.PrefabFolders ?? Array.Empty<string>())))
                NetworkPrefabFinder.Refresh(settings);

            EditorGUILayout.Space();
            _problems.Clear();
            settings.Validate(_problems);
            for (int i = 0; i < _problems.Count; i++)
                EditorGUILayout.HelpBox(_problems[i], MessageType.Warning);

            InterestGrid grid   = settings.MakeInterestGrid();
            int          custom = Mathf.Max(0, settings.CustomInterestGroupCount);
            EditorGUILayout.HelpBox(settings.EnableAreaOfInterest
                                        ? $"Interest management uses {grid.GroupsNeeded} interest groups: 1 for everyone, {custom} custom ones, and one for each cell of the {grid.Layers} area of interest layer(s)."
                                        : $"Interest management uses {grid.GroupsNeeded} interest groups: 1 for everyone and {custom} custom ones.", MessageType.None);
        }

        private SerializedProperty Find(string name) => serializedObject.FindProperty(name);

        private static List<NetickConfigSection> FindSections()
        {
            var sections = new List<NetickConfigSection>();
            foreach (Type t in TypeCache.GetTypesDerivedFrom<NetickConfigSection>())
                if (!t.IsAbstract)
                    sections.Add((NetickConfigSection)Activator.CreateInstance(t, true));
            sections.Sort((a, b) => string.CompareOrdinal(a.Title, b.Title));
            return sections;
        }

        private void Field(string name, string label) => NetickEditorGUI.Field(target, Find(name), label);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Field(string name, string label, int cap)
        {
            var property = Find(name);
            NetickEditorGUI.Field(target, property, label);
            Cap(property, cap);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Cap(SerializedProperty property, int cap)
        {
            if (property.intValue > cap)
                property.intValue = cap;
        }

        private void DrawPrefabs(NetickConfig settings, bool find)
        {
            NetickEditorGUI.Label(target, "What is this?", "", PrefabsHelp);
            using (new EditorGUI.DisabledScope(Application.isPlaying))
            {
                Field("AutoGetPrefabs", "Auto Get Prefabs");
                if (find)
                {
                    Field("PrefabFolders", "Paths");
                    if (GUILayout.Button("Regenerate"))
                        NetworkPrefabFinder.Refresh(settings);
                }

                using (new EditorGUI.DisabledScope(find))
                    EditorGUILayout.PropertyField(Find("Prefabs"), new GUIContent(find ? $"Prefabs (found: {settings.Prefabs.Count})" : "Prefabs"), true);
            }

            if (settings.Prefabs.Count == 0)
                EditorGUILayout.HelpBox("No network prefabs in the prefab list.", MessageType.Info);
        }

        private void DrawOrder()
        {
            NetickEditorGUI.Label(target, "What is this?", "", OrderHelp);
            if (_order == null || _orderRevision != ExecutionOrderBaker.Revision)
            {
                var types = new List<(Type type, int order)>();
                foreach (Type t in TypeCache.GetTypesDerivedFrom<NetickBehaviour>())
                    if (!t.IsAbstract && !t.IsGenericTypeDefinition)
                        types.Add((t, ExecutionOrderBaker.OrderOf(t)));
                types.Sort((a, b) => a.order != b.order ? a.order.CompareTo(b.order) : string.CompareOrdinal(a.type.FullName, b.type.FullName));
                _order         = types.ConvertAll(e => (e.type.Name, e.order));
                _orderRevision = ExecutionOrderBaker.Revision;
            }

            EditorGUILayout.LabelField("Execution order is from top to bottom:", EditorStyles.boldLabel);
            var icon = EditorGUIUtility.IconContent("cs Script Icon").image;
            foreach (var (name, order) in _order)
                EditorGUILayout.LabelField(new GUIContent(" " + name, icon), new GUIContent(order.ToString()));
        }
    }
}
