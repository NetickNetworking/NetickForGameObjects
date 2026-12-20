using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>The NetworkTransform inspector; NetworkRigidbody and NetworkRigidbody2D add how they follow. What
    /// every peer must agree on is locked while playing.</summary>
    [CustomEditor(typeof(NetworkTransform), true)]
    [CanEditMultipleObjects]
    public sealed class NetworkTransformEditor : UnityEditor.Editor
    {
        private const string RenderTransformHelp   = "The interpolated part of the object. Divide the object in two: the simulation, this GameObject, with its " +
                                                   "colliders and gameplay components; and the view, a child holding the renderers, which this moves.\n\n" +
                                                   "Without it, peers that do not simulate the object interpolate this transform itself.";
        private const string SettingsHelp          = "What is replicated, and whether position and rotation are kept to the precisions under Advanced " +
                                            "(compressed) or synced as full floats. Every peer must use the same.";
        private const string SourceHelp            = "Which timeline the pose is interpolated on. Auto: the object's own prediction or simulation when this peer " +
                                          "predicts or owns it, else the states it receives. Local and Remote choose one.";
        private const string InterpolateHelp       = "Peers that do not simulate the object show it interpolated between ticks instead of at each tick's pose.";
        private const string StateOwnerHelp        = "With a Render Transform: the state owner shows it interpolated between the last two ticks. Turn it off " +
                                              "when the state owner moves the object every frame, in Update: the Render Transform then stays on the object.";
        private const string SyncParentHelp        = "Whether this transform's parent is networked: SetParent moves it under another object, or a part of one, " +
                                                    "on every peer. Auto: on for the transform on its object's own GameObject, off deeper in the prefab. " +
                                                    "Every peer must use the same.";
        private const string SpaceHelp             = "World: the pose in the scene. Local: the pose relative to the parent, which every peer must then share. " +
                                               "Unused while Sync Parent is on: the pose is relative to the networked parent, and in the scene at home.";
        private const string TeleportDistanceHelp  = "A step of at least this many metres between two received poses is shown as a jump instead of a glide. " +
                                                    "Teleport() makes the jump explicit.";
        private const string AoiHelp               = "The object's area of interest cell comes from this transform. Off, the object stays in its cell until NetworkObject.UpdateAoI is called.";
        private const string PrecisionHelp         = "Decimal places the position is kept to when compressed. Coarser syncs less. Every peer must use the same.";
        private const string RotationPrecisionHelp = "Decimal places each rotation component is kept to when compressed. Every peer must use the same.";
        private const string CorrectionHelp        = "With a Render Transform: when a client that predicts the object learns it predicted wrong, the object takes " +
                                              "the corrected pose at once and the Render Transform glides onto it.\n\n" +
                                              "When the state owner or input owner changes, what is shown glides from where it was onto the pose shown from " +
                                              "then on. Without a Render Transform, only on a peer that stops owning or predicting the object.";
        private const string MultiplierHelp        = "How fast a correction glides away: about 1/this seconds to settle.";
        private const string ErrorThresholdHelp    = "A correction larger than this many metres snaps instead of gliding.";

        private static readonly System.Collections.Generic.List<SetupProblem> _problems = new();

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            bool body = target is NetworkRigidbody || target is NetworkRigidbody2D;
            if (!Application.isPlaying && targets.Length == 1)
            {
                SetupChecks.CheckBehaviour((NetworkBehaviour)target, _problems);
                SetupChecks.CheckTransform((NetworkTransform)target, _problems);
                SetupChecks.Draw(_problems);
            }

            NetickEditorGUI.Field(target, Find("_renderTransform"), "Render Transform", RenderTransformHelp);
            using (new EditorGUI.DisabledScope(Application.isPlaying))
            {
                NetickEditorGUI.Field(target, Find("_settings"), "Settings", SettingsHelp);
                NetickEditorGUI.Field(target, Find("_syncParent"), "Sync Parent", SyncParentHelp);
            }

            NetickEditorGUI.Field(target, Find("_interpolationSource"), "Interpolation Source", SourceHelp);
            NetickEditorGUI.Field(target, Find("_interpolate"), "Interpolate", InterpolateHelp);
            if (!body)
                NetickEditorGUI.Field(target, Find("_interpolateStateOwner"), "Interpolate State Owner", StateOwnerHelp);
            EditorGUILayout.Space(3f);

            if (NetickEditorGUI.Section("TransformAdvanced", "Advanced", false))
                using (new EditorGUI.DisabledScope(Application.isPlaying))
                {
                    if (!body)
                        using (new EditorGUI.DisabledScope(SyncsParent()))
                            NetickEditorGUI.Field(target, Find("_transformSpace"), "Transform Space", SpaceHelp);
                    NetickEditorGUI.Field(target, Find("_teleportDistance"), "Teleport Distance", TeleportDistanceHelp);
                    NetickEditorGUI.Field(target, Find("_useForAOIPosition"), "Use For AOI Position", AoiHelp);
                    Precision(target, "_positionDecimals", "Position Precision", NetworkTransformRepConditions.CompressPosition, PrecisionHelp);
                    Precision(target, "_rotationDecimals", "Rotation Precision", NetworkTransformRepConditions.CompressRotation, RotationPrecisionHelp);
                }

            NetickEditorGUI.EndSection();

            if (NetickEditorGUI.Section("TransformCorrection", "Prediction Error Correction Smoothing", false))
            {
                using (new EditorGUI.DisabledScope(Application.isPlaying))
                    NetickEditorGUI.Field(target, Find("_smoothCorrections"), "Enable", CorrectionHelp);
                NetickEditorGUI.Field(target, Find("_correctionMultiplier"), "Correction Multiplier", MultiplierHelp);
                NetickEditorGUI.Field(target, Find("_teleportErrorThreshold"), "Teleport Error Threshold", ErrorThresholdHelp);
            }

            NetickEditorGUI.EndSection();
            serializedObject.ApplyModifiedProperties();
        }

        private SerializedProperty Find(string name) => serializedObject.FindProperty(name);

        private bool SyncsParent()
        {
            var           nt     = (NetworkTransform)target;
            NetworkObject no     = nt.GetComponentInParent<NetworkObject>(true);
            bool          nested = no != null && no.transform.parent != null && no.transform.parent.GetComponentInParent<NetworkObject>(true) != null;
            return targets.Length == 1 && nt.WantsParent && !nested;
        }

        private void Precision(Object inspected, string field, string label, NetworkTransformRepConditions compress, string help)
        {
            var  settings = (NetworkTransformRepConditions)Find("_settings").intValue;
            bool on       = (settings & compress) != 0;
            var  digits   = Find(field);
            using (new EditorGUI.DisabledScope(!on))
                NetickEditorGUI.IntSlider(inspected, digits, label, 1, 5, help);
            EditorGUILayout.LabelField(" ", on ? Mathf.Pow(10, -digits.intValue).ToString("0.#####") : "full floats");
        }
    }
}
