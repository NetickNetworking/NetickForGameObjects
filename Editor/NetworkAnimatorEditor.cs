using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>The NetworkAnimator inspector (Settings, Interpolation Source), showing while editing what the
    /// Animator Controller makes it sync: its parameters, triggers and layers.</summary>
    [CustomEditor(typeof(NetworkAnimator))]
    public sealed class NetworkAnimatorEditor : UnityEditor.Editor
    {
        private const string AnimatorHelp     = "The Animator to drive. Empty: the first one on this object or under it, so the model can sit under a " +
                                            "NetworkTransform's Render Transform.";
        private const string SettingsHelp     = "What is replicated besides the parameters, which always are. Sync Layer Weights: the weights of the " +
                                            "layers above the base layer, set with SetLayerWeight. Sync State: the state each layer is in, sampled on " +
                                            "the state owner, so other peers are moved there when they drift, join late or regain interest. Every peer must use the same.";
        private const string SourceHelp       = "Which timeline the Animator follows. Auto: this peer's own for an object it simulates, the received one for anyone else's.";
        private const string CorrectAfterHelp = "Seconds another peer's object may show a different state than its state owner's before it is moved there.";
        private const string FadeHelp         = "Seconds a correction crossfades over.";

        private static readonly string[]      SettingNames = { "Sync Layer Weights", "Sync State" };
        private static readonly StringBuilder Text         = new();

        private static readonly System.Collections.Generic.List<SetupProblem> _problems = new();

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var animator = (NetworkAnimator)target;
            if (!Application.isPlaying)
            {
                SetupChecks.CheckBehaviour(animator, _problems);
                SetupChecks.Draw(_problems);
            }

            NetickEditorGUI.Field(target, Find("_animator"), "Animator", AnimatorHelp);
            Animator driven = animator.Animator;
            if (Find("_animator").objectReferenceValue == null && driven != null)
                EditorGUILayout.LabelField(" ", $"Drives '{driven.name}'", EditorStyles.miniLabel);

            using (new EditorGUI.DisabledScope(Application.isPlaying))
                Settings();
            NetickEditorGUI.Field(target, Find("_interpolationSource"), "Interpolation Source", SourceHelp);
            EditorGUILayout.Space(3f);

            if (NetickEditorGUI.Section("AnimatorCorrection", "State Correction", false))
                using (new EditorGUI.DisabledScope(!Find("_syncState").boolValue))
                {
                    NetickEditorGUI.Field(target, Find("_correctAfter"), "Correct After", CorrectAfterHelp);
                    NetickEditorGUI.Field(target, Find("_correctionFade"), "Correction Fade", FadeHelp);
                }

            NetickEditorGUI.EndSection();
            serializedObject.ApplyModifiedProperties();

            if (NetickEditorGUI.Section("AnimatorSynced", "Synced"))
                Synced(driven);
            NetickEditorGUI.EndSection();
        }

        private SerializedProperty Find(string name) => serializedObject.FindProperty(name);

        private void Settings()
        {
            SerializedProperty weights = Find("_syncLayerWeights"), state = Find("_syncState");
            int mask = (weights.boolValue ? 1 : 0) | (state.boolValue ? 2 : 0);
            int now  = NetickEditorGUI.Mask(target, "Settings", mask, SettingNames, SettingsHelp);
            weights.boolValue = (now & 1) != 0;
            state.boolValue   = (now & 2) != 0;
        }

        private void Synced(Animator driven)
        {
            if (driven == null)
            {
                EditorGUILayout.HelpBox("No Animator on this object or under it: there is nothing to drive.", MessageType.Warning);
                return;
            }

            RuntimeAnimatorController runtime = driven.runtimeAnimatorController;
            if (runtime is AnimatorOverrideController overrides)
                runtime = overrides.runtimeAnimatorController;
            if (!(runtime is AnimatorController controller))
            {
                EditorGUILayout.HelpBox("The Animator has no controller. Give it one on the prefab: its parameters and layers decide what is synced, " +
                                        "so every peer needs the same one.", MessageType.Warning);
                return;
            }

            int values = 0, triggers = 0;
            Text.Clear();
            foreach (AnimatorControllerParameter p in controller.parameters)
            {
                if (p.type == AnimatorControllerParameterType.Trigger)
                    triggers++;
                else
                    values++;
                Text.Append(Text.Length > 0 ? ", " : "").Append(p.name).Append(" (").Append(p.type).Append(')');
            }

            int layers = controller.layers.Length;
            EditorGUILayout.LabelField("Controller", controller.name);
            EditorGUILayout.LabelField("Parameters", values + triggers == 0 ? "none" : $"{values} value(s), {triggers} trigger(s)");
            if (Text.Length > 0)
                EditorGUILayout.LabelField(Text.ToString(), EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.LabelField("Layers", Find("_syncState").boolValue ? $"{layers}, each with its state" : layers.ToString());
            if (Find("_syncLayerWeights").boolValue && layers < 2)
                EditorGUILayout.HelpBox("Sync Layer Weights is on, but the controller has only the base layer, whose weight is always 1.", MessageType.Info);
        }
    }
}
