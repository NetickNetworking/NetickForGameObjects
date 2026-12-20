using Netick.Unity;
using UnityEngine;
using UnityEngine.Serialization;

namespace Netick.Unity
{
    /// <summary>Prototyping replay controls: a bar along the bottom of the screen while a sandbox plays a replay, with
    /// a timeline to scrub, pause, skips, speeds, and Live or Stop. Space pauses. It drives the sandbox it listens to,
    /// else the focused one.</summary>
    [AddComponentMenu("Netick/Samples/Replay Timeline")]
    public sealed class ReplayTimeline : NetworkEventsListener
    {
        [FormerlySerializedAs("ReplayBarHeight")]
        [SerializeField] private float   _barHeight   = 64f;
        [Tooltip("Seconds a skip button moves, at most; shorter replays skip a fifth of their length.")]
        [SerializeField] private float   _skipSeconds = 5f;
        [SerializeField] private float[] _speeds      = { 0.25f, 0.5f, 1f, 2f };

        private readonly GUIContent _time         = new();
        private GUIContent[]        _speedLabels;
        private int                 _shownSeconds = -1, _shownLength = -1;

        private NetworkSandbox Shown => Sandbox != null ? Sandbox : Network.Focused;

        private void OnGUI()
        {
            NetworkSandbox s = Shown;
            Replay         r = s != null && s.IsRunning && s.Replay != null && s.Replay.IsPlaying ? s.Replay : null;
            if (r == null)
                return;

            Event e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Space)
            {
                r.Paused = !r.Paused;
                e.Use();
            }

            GUILayout.BeginArea(new Rect(0f, Screen.height - _barHeight, Screen.width, _barHeight), GUI.skin.box);
            Timeline(r);
            Controls(r, s);
            GUILayout.EndArea();
        }

        private static void Timeline(Replay r)
        {
            float length = Mathf.Max(r.Duration, 0.001f);
            float now    = Mathf.Min(r.Position, length);
            float moved  = GUILayout.HorizontalSlider(now, 0f, length, GUILayout.ExpandWidth(true));
            if (Mathf.Abs(moved - now) > 1e-4f)
                r.SeekToTime(moved);
        }

        private void Controls(Replay r, NetworkSandbox sandbox)
        {
            float length = r.Duration, skip = Mathf.Min(length * 0.2f, _skipSeconds);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<<", GUILayout.Width(40f)))
                r.SeekToTimeRelative(-skip);
            if (GUILayout.Button(r.Paused ? "Play" : "Pause", GUILayout.Width(60f)))
                r.Paused = !r.Paused;
            if (GUILayout.Button(">>", GUILayout.Width(40f)))
                r.SeekToTimeRelative(skip);
            GUILayout.Space(12f);
            if (_speedLabels == null || _speedLabels.Length != _speeds.Length)
            {
                _speedLabels = new GUIContent[_speeds.Length];
                for (int i = 0; i < _speeds.Length; i++)
                    _speedLabels[i] = new GUIContent($"{_speeds[i]:0.##}x");
            }

            for (int i = 0; i < _speeds.Length; i++)
            {
                bool current = Mathf.Approximately(r.Speed, _speeds[i]);
                if (GUILayout.Toggle(current, _speedLabels[i], GUI.skin.button, GUILayout.Width(48f)) && !current)
                    r.Speed = _speeds[i];
            }

            GUILayout.Space(12f);
            GUILayout.Label(TimeText(r.Position, length), GUILayout.Width(110f));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Stop", GUILayout.Width(60f)))
                sandbox.Shutdown();
            GUILayout.EndHorizontal();
        }

        private GUIContent TimeText(float time, float length)
        {
            int now = Mathf.FloorToInt(time), total = Mathf.CeilToInt(length);
            if (now != _shownSeconds || total != _shownLength)
            {
                _shownSeconds = now;
                _shownLength  = total;
                _time.text    = $"{now / 60}:{now % 60:00} / {total / 60}:{total % 60:00}";
            }

            return _time;
        }
    }
}
