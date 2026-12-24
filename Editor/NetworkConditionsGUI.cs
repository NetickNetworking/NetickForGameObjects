using Netick;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    internal static class NetworkConditionsGUI
    {
        private const string PresetHelp      = "A network to start from. Rough figures for trying a game, not measurements of any provider. " +
                                               "Changing a value makes the conditions Custom.";
        private const string LatencyHelp     = "Milliseconds added to every datagram, each way: RTT includes it twice.";
        private const string JitterHelp      = "How far delays wander above the latency. About two datagrams in three arrive within this of it, nearly " +
                                               "all within three times it. Datagrams keep their order, so a late one holds back those behind it.";
        private const string LossHelp        = "The share of datagrams lost, on average.";
        private const string BurstHelp       = "How many datagrams in a row a loss takes, on average. 1 loses them one at a time; more loses them " +
                                               "in bursts, as Wi-Fi and mobile connections do.";
        private const string ReorderHelp     = "The share of datagrams held back so later ones overtake them.";
        private const string DuplicationHelp = "The share of datagrams that arrive twice.";
        private const string SpikeEveryHelp  = "Seconds between lag spikes, on average. 0 has none.";
        private const string SpikeHelp       = "Milliseconds a lag spike stalls the connection: what is sent meanwhile arrives together after it.";
        private const string CutHelp         = "Drop every datagram and keepalive in both directions, as an unplugged cable, so the connection times out.";

        private static readonly string[] Names = BuildNames();

        private static string[] BuildNames()
        {
            NetworkPreset[] presets = NetworkConditions.Presets;
            var             names   = new string[presets.Length + 1];
            for (int i = 0; i < presets.Length; i++)
                names[i] = NetworkConditions.NameOf(presets[i]);
            names[^1] = "Custom";
            return names;
        }

        internal static string Describe(NetworkConditions c) => c.Cut ? "Cut" : c.TryGetPreset(out NetworkPreset p) ? NetworkConditions.NameOf(p) : "Custom";

        internal static bool Draw(Object inspected, NetworkConditions c, Object undo = null)
        {
            EditorGUI.BeginChangeCheck();
            bool cut = NetickEditorGUI.Toggle(inspected, "Cut Connection", c.Cut, CutHelp);
            if (EditorGUI.EndChangeCheck())
            {
                Record(undo);
                c.Cut = cut;
                return true;
            }

            int shown  = c.TryGetPreset(out NetworkPreset preset) ? (int)preset : Names.Length - 1;
            int picked = NetickEditorGUI.Popup(inspected, "Preset", shown, Names, PresetHelp);
            if (picked != shown && picked < NetworkConditions.Presets.Length)
            {
                Record(undo);
                c.CopyFrom(NetworkConditions.From(NetworkConditions.Presets[picked]));
                return true;
            }

            EditorGUI.BeginChangeCheck();
            int   latency = NetickEditorGUI.IntSlider(inspected, "Latency (ms)", c.LatencyMs, 0, 1000, LatencyHelp);
            int   jitter  = NetickEditorGUI.IntSlider(inspected, "Jitter (ms)", c.JitterMs, 0, 500, JitterHelp);
            float loss    = NetickEditorGUI.Slider(inspected, "Packet Loss (%)", c.PacketLoss * 100f, 0f, 100f, LossHelp);
            float burst   = NetickEditorGUI.Slider(inspected, "Loss Burst", c.LossBurst, 1f, 20f, BurstHelp);
            float reorder = NetickEditorGUI.Slider(inspected, "Reordering (%)", c.Reordering * 100f, 0f, 50f, ReorderHelp);
            float copies  = NetickEditorGUI.Slider(inspected, "Duplication (%)", c.Duplication * 100f, 0f, 20f, DuplicationHelp);
            float every   = NetickEditorGUI.Slider(inspected, "Spike Interval (s)", c.SpikeIntervalSeconds, 0f, 120f, SpikeEveryHelp);
            int   spike   = NetickEditorGUI.IntSlider(inspected, "Spike (ms)", c.SpikeMs, 0, 3000, SpikeHelp);
            if (!EditorGUI.EndChangeCheck())
                return false;

            Record(undo);
            c.LatencyMs            = latency;
            c.JitterMs             = jitter;
            c.PacketLoss           = loss / 100f;
            c.LossBurst            = burst;
            c.Reordering           = reorder / 100f;
            c.Duplication          = copies / 100f;
            c.SpikeIntervalSeconds = every;
            c.SpikeMs              = spike;
            if (undo != null)
                EditorUtility.SetDirty(undo);
            return true;
        }

        private static void Record(Object undo)
        {
            if (undo == null)
                return;
            Undo.RecordObject(undo, "Network Conditions");
            EditorUtility.SetDirty(undo);
        }
    }
}
