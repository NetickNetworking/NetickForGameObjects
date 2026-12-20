using Netick.Unity;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>The NetworkObject inspector: identity first, the object's settings, then interest management and
    /// info. While playing it adds the live sandbox, the state and input owners, and a few debugging actions.</summary>
    [CustomEditor(typeof(NetworkObject))]
    public sealed class NetworkObjectEditor : UnityEditor.Editor
    {
        private const string IdHelp             = "The object's id, the same on every peer. -1 until the object is spawned, which for a client means until it " +
                                      "has received it.";
        private const string SandboxHelp        = "The sandbox this object belongs to.";
        private const string InputOwnerHelp     = "The player whose input drives this object.";
        private const string StateOwnerHelp     = "The peer whose state of this object everyone else follows.";
        private const string PredictionModeHelp = "Which predicting clients simulate this object ahead of the server: the one whose player drives it " +
                                                  "(Input Source), or every client. With Everyone, its input-owner-only properties go to every peer.";
        private const string LoopHelp           = "Call this object's NetworkFixedUpdate, NetworkUpdate and NetworkRender. Off, NetworkStart and NetworkDestroy " +
                                        "still run, its state still replicates and its change callbacks and RPCs still arrive, but nothing is called per " +
                                        "tick or per frame. Useful for objects in the thousands.";
        private const string PersistentHelp     = "Instances survive a scene change, as DontDestroyOnLoad. Only for prefabs.";
        private const string PlayerObjectHelp   = "The object a player drives: NetworkSandbox.GetPlayerObject finds it by its input owner, unless " +
                                                  "NetworkSandbox.SetPlayerObject chose another for that player.";
        private const string SpawnPoseHelp      = "Sync the pose an instance is spawned at, so other peers place it there. Only for an object whose root has no " +
                                             "NetworkTransform or NetworkRigidbody, which sync it themselves.";
        private const string PrefabListHelp     = "Auto Get Prefabs puts this prefab in the prefab list. Turn it off for one the game registers itself " +
                                              "(NetworkSandbox.RegisterPrefab), such as one in an AssetBundle or Addressables, so that a build does not also hold it.";
        private const string FilterHelp         = "Who receives this object. Global: everyone. Area Of Interest: the peers whose areas overlap the cell it is in, " +
                                            "which needs Area Of Interest on in the Netick Config. Custom: the peers subscribed to its interest group.";
        private const string LayerHelp          = "Which area of interest grid the object is placed in.";
        private const string GroupHelp          = "The custom interest group instances start in, numbered from 0. There are Custom Interest Group Count of them.";
        private const string StateLeaveHelp     = "When the peer that owns this object's state leaves: destroy the object, or let the host take it over.";
        private const string InputLeaveHelp     = "When the player driving this object leaves: keep the object, or destroy it.";
        private const string RequestsHelp       = "How the state owner answers another peer's RequestStateOwnership. Auto refuses in a host-client session " +
                                                  "(Authoritative on or off) and grants in a peer-to-peer one. Grant and Refuse always do; Explicit calls its " +
                                                  "scripts (OnStateOwnershipRequested), which call GrantStateOwnership or RefuseStateOwnership.";

        private static readonly System.Collections.Generic.List<SetupProblem> _problems = new();

        public override bool RequiresConstantRepaint() => Application.isPlaying;

        public override void OnInspectorGUI()
        {
            var no = (NetworkObject)target;
            serializedObject.Update();

            if (!no.IsSceneObject && no.transform.parent != null && no.transform.parent.GetComponentInParent<NetworkObject>(true) != null)
                EditorGUILayout.HelpBox("Nested in a prefab: spawned, owned and despawned with its root, whose Persistent, leave and request settings apply.",
                                        MessageType.Info);
            if (!Application.isPlaying && no.gameObject.scene.IsValid() && !EditorUtility.IsPersistent(no) && no.SceneId < 0)
                EditorGUILayout.HelpBox("This scene object gets its id when the scene is saved, or from Tools > Netick > Register Scene Objects.",
                                        MessageType.Warning);
            if (!Application.isPlaying)
            {
                NetickConfig  settings = NetickConfig.Default;
                NetworkObject prefab   = SetupChecks.PrefabAssetOf(no);
                SetupChecks.Check(no, settings, _problems);
                SetupChecks.CheckListed(prefab, settings, _problems);
                SetupChecks.Draw(_problems, prefab, settings);
            }

            bool live = Application.isPlaying && no.Sandbox != null;
            if (live)
                NetickEditorGUI.Label(no, "Sandbox", $"{no.Sandbox.Name}   ({no.Sandbox.Mode}, peer {no.Sandbox.LocalPeer})", SandboxHelp);
            NetickEditorGUI.Label(no, "Network Id", live && no.IsValid ? no.Id.ToString() : "Determined at Runtime", IdHelp);
            if (live && no.IsValid)
            {
                NetickEditorGUI.Label(no, "Input Owner", !no.InputOwner.IsValid ? "none" : no.IsInputOwner ? $"{no.InputOwner} (this sandbox)" : no.InputOwner.ToString(),
                                      InputOwnerHelp);
                NetickEditorGUI.Label(no, "State Owner", no.IsStateOwner ? $"{no.StateOwner} (this sandbox)" : no.StateOwner.ToString(), StateOwnerHelp);
            }

            using (new EditorGUI.DisabledScope(Application.isPlaying))
            {
                NetickEditorGUI.Field(no, Find("_predictionMode"), "Prediction Mode", PredictionModeHelp);
                NetickEditorGUI.Field(no, Find("_addToNetworkLoop"), "Add To Network Loop", LoopHelp);
                using (new EditorGUI.DisabledScope(no.IsSceneObject))
                    NetickEditorGUI.Field(no, Find("_isPersistent"), "Persistent", PersistentHelp);
                NetickEditorGUI.Field(no, Find("_isPlayerObject"), "Player Object", PlayerObjectHelp);
                using (new EditorGUI.DisabledScope(no.IsSceneObject))
                    NetickEditorGUI.Field(no, Find("_syncSpawnPose"), "Sync Spawn Pose", SpawnPoseHelp);
                using (new EditorGUI.DisabledScope(no.IsSceneObject))
                    NetickEditorGUI.Field(no, Find("_addToPrefabList"), "Add To Prefab List", PrefabListHelp);
            }

            EditorGUILayout.Space(3f);
            if (NetickEditorGUI.Section("ObjectInterest", "Interest Management"))
                using (new EditorGUI.DisabledScope(Application.isPlaying))
                {
                    var filter = Find("BroadPhaseFilter");
                    NetickEditorGUI.Field(no, filter, "Broad Phase Filter", FilterHelp);
                    if (filter.enumValueIndex == (int)BroadPhaseFilter.AreaOfInterest)
                        NetickEditorGUI.Field(no, Find("AoILayer"), "AoI Layer", LayerHelp);
                    else if (filter.enumValueIndex == (int)BroadPhaseFilter.Custom)
                        NetickEditorGUI.Field(no, Find("_interestGroup"), "Interest Group", GroupHelp);
                }

            NetickEditorGUI.EndSection();

            if (NetickEditorGUI.Section("ObjectOwnership", "Ownership"))
                using (new EditorGUI.DisabledScope(Application.isPlaying))
                {
                    NetickEditorGUI.Field(no, Find("_stateOwnerLeave"), "State Owner Leaves", StateLeaveHelp);
                    NetickEditorGUI.Field(no, Find("_inputOwnerLeave"), "Input Owner Leaves", InputLeaveHelp);
                    NetickEditorGUI.Field(no, Find("_stateOwnershipRequests"), "State Ownership Requests", RequestsHelp);
                }

            NetickEditorGUI.EndSection();
            serializedObject.ApplyModifiedProperties();

            if (NetickEditorGUI.Section("ObjectInfo", "Info", false))
                DrawInfo(no, live);
            NetickEditorGUI.EndSection();

            if (live && no.IsValid)
            {
                if (NetickEditorGUI.Section("ObjectReceivers", "Receivers", false))
                    DrawReceivers(no);
                NetickEditorGUI.EndSection();
            }
        }

        private static readonly System.Collections.Generic.List<(NetworkPlayerId peer, long slot)> _conns = new();

        private static void DrawReceivers(NetworkObject no)
        {
            NetworkSandbox s     = no.Sandbox;
            int            group = s.World.Group(no.Entity);
            string         where = group == 0 ? "everyone"
                                 : no.BroadPhaseFilter == BroadPhaseFilter.AreaOfInterest ? $"area of interest, its cell's group {group}" : $"custom group {group - 1}";
            EditorGUILayout.LabelField("Interest", where);
            if (!no.IsStateOwner && !s.IsServer)
            {
                EditorGUILayout.LabelField("This peer", no.IsInterested ? "receives it" : "does not: it is out of this peer's interest, frozen");
                return;
            }

            s.GetConnections(_conns);
            if (_conns.Count == 0)
                EditorGUILayout.LabelField("Synced to", "no one: this sandbox has no connections");
            foreach (var (peer, slot) in _conns)
            {
                string state = no.SyncStateFor(peer, slot, out int every) switch
                {
                    NetworkObject.SyncState.ItsStateOwner => "its state owner, which syncs it",
                    NetworkObject.SyncState.NotInterested => $"not synced: not interested in group {group}",
                    NetworkObject.SyncState.Hidden => "not synced: hidden from it",
                    _ => every > 1 ? $"synced every {every} ticks" : "synced",
                };
                EditorGUILayout.LabelField($"Peer {peer}", state);
            }
        }

        private SerializedProperty Find(string name) => serializedObject.FindProperty(name);

        private static void DrawInfo(NetworkObject no, bool live)
        {
            if (!no.IsSceneObject)
                EditorGUILayout.LabelField("Prefab Id", no.PrefabId.ToString());
            EditorGUILayout.LabelField("Scene Id", no.SceneId.ToString());
            EditorGUILayout.LabelField("Is Scene Object", no.IsSceneObject.ToString());
            if (!live)
                return;

            var s = no.Sandbox;
            if (!no.IsValid)
            {
                EditorGUILayout.HelpBox(no.IsSceneObject ? "Waiting for the session host's state." : "Despawned.", MessageType.Info);
                return;
            }

            bool enabled = s.World.IsEnabled(no.Entity);
            EditorGUILayout.LabelField("State", (enabled ? "enabled" : "disabled") + (no.IsPredictedSpawn ? ", predicted spawn awaiting the server" : ""));
            EditorGUILayout.LabelField("Simulation", (no.IsStateOwner ? "owned here" : no.IsPredicted ? "predicted here" : "follows its state owner") +
                                       (no.IsInNetworkLoop ? "" : ", outside the network loop"));

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!s.IsRunning || Network.Focused == s))
                    if (GUILayout.Button(new GUIContent("Focus", "Show this sandbox and give it input."), EditorStyles.miniButtonLeft))
                        Network.Focus(s);
                if (GUILayout.Button(no.IsInNetworkLoop ? new GUIContent("Remove From Loop", "Stop calling its tick and render callbacks in this sandbox.")
                                         : new GUIContent("Add To Loop", "Call its tick and render callbacks in this sandbox again."), EditorStyles.miniButtonMid))
                {
                    if (no.IsInNetworkLoop)
                        s.RemoveFromLoop(no);
                    else
                        s.AddToLoop(no);
                }

                using (new EditorGUI.DisabledScope(no.IsStateOwner || !enabled))
                    if (GUILayout.Button(new GUIContent("Request State Ownership", "Ask the state owner to hand this object to this sandbox."), EditorStyles.miniButtonMid))
                        no.RequestStateOwnership();
                using (new EditorGUI.DisabledScope(!no.IsStateOwner))
                    if (GUILayout.Button(new GUIContent("Despawn", "Remove this object for every peer."), EditorStyles.miniButtonRight))
                        s.Destroy(no);
            }
        }
    }
}
