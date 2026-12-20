using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Netick;
using Netick.Unity;
using UnityEngine;
using UnityEngine.Serialization;
using Network = Netick.Unity.Network;

namespace Netick.Samples
{
    /// <summary>A prototyping overlay: one sandbox's connection figures in a corner of the screen, titles and values in
    /// two columns. It draws the sandbox it listens to, else the focused one, and rebuilds its text a few times a
    /// second, not every frame.</summary>
    [AddComponentMenu("Netick/Samples/Network Info")]
    public sealed class NetworkInfo : NetworkEventsListener
    {
        // Plain text with no background, 27 by 20 pixels in from its corner.

        public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

        [FormerlySerializedAs("TextAnchor")]
        [SerializeField] private Corner _corner         = Corner.TopLeft;
        [SerializeField] private int    _fontSize       = 14;
        [Tooltip("Seconds between refreshes of the figures.")]
        [SerializeField] private float  _refreshSeconds = 0.25f;
        [Tooltip("What each part of the frame takes, with Enable Profiling on in the settings.")]
        [FormerlySerializedAs("ShowProfilerStats")]
        [SerializeField] private bool   _showProfilerStats;
        [Header("Warnings")]
        [FormerlySerializedAs("MediumLatencyThreshold")]
        [SerializeField] private float _slowRttMs       = 150f;
        [FormerlySerializedAs("HighLatencyThreshold")]
        [SerializeField] private float _badRttMs        = 250f;
        [Tooltip("Percent of packets lost.")]
        [FormerlySerializedAs("MediumPacketLossThreshold")]
        [SerializeField] private float _someLossPercent = 1f;
        [FormerlySerializedAs("HighPacketLossThreshold")]
        [SerializeField] private float _badLossPercent  = 10f;

        private readonly List<(NetworkPlayerId peer, long slot)> _connections = new();
        private readonly List<(string title, string value)>      _lines       = new();
        private readonly GUIContent                              _content     = new();
        private float                                            _nextRefresh, _titleWidth, _valueWidth;
        private bool                                             _measured;
        private GUIStyle                                         _style;

        private const float OffsetX = 27f, OffsetY = 20f;

        private NetworkSandbox Shown => Sandbox != null ? Sandbox : Network.Focused;

        private void Update()
        {
            if (Time.unscaledTime < _nextRefresh)
                return;
            _nextRefresh = Time.unscaledTime + Mathf.Max(0.05f, _refreshSeconds);
            _lines.Clear();
            NetworkSandbox s = Shown;
            if (s != null && s.IsRunning && s.IsVisible)
                Describe(s);
            _measured = false;
        }

        private void OnGUI()
        {
            if (_lines.Count == 0)
                return;
            _style          ??= new GUIStyle(GUI.skin.label) { richText = true, wordWrap = false, padding = new RectOffset(0, 0, 0, 0), margin = new RectOffset(0, 0, 0, 0) };
            _style.fontSize = _fontSize;
            if (!_measured)
                Measure();
            float line = Mathf.Ceil(_style.lineHeight) + 1f;
            float x    = _corner is Corner.TopLeft or Corner.BottomLeft ? OffsetX : Screen.width - OffsetX - _titleWidth - _valueWidth;
            float topY = _corner == Corner.TopRight && GameStarter.TopRightBottom > 0f ? Mathf.Max(OffsetY, GameStarter.TopRightBottom) : OffsetY;
            float y    = _corner is Corner.TopLeft or Corner.TopRight ? topY : Screen.height - OffsetY - _lines.Count * line;
            foreach (var (title, value) in _lines)
            {
                GUI.Label(new Rect(x, y, _titleWidth + _valueWidth, line), title, _style);
                if (value.Length > 0)
                    GUI.Label(new Rect(x + _titleWidth, y, _valueWidth, line), value, _style);
                y += line;
            }
        }

        private void Measure()
        {
            _measured   = true;
            _titleWidth = _valueWidth = 0f;
            for (int i = 1; i < _lines.Count; i++)
            {
                _content.text = _lines[i].title;
                _titleWidth   = Mathf.Max(_titleWidth, _style.CalcSize(_content).x);
                _content.text = _lines[i].value;
                _valueWidth   = Mathf.Max(_valueWidth, _style.CalcSize(_content).x);
            }

            _titleWidth   += 12f;
            _content.text = _lines[0].title;
            _valueWidth   = Mathf.Max(_valueWidth, _style.CalcSize(_content).x - _titleWidth);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Line(string title, string value) => _lines.Add((title, value));

        private void Describe(NetworkSandbox s)
        {
            string name = !string.IsNullOrEmpty(s.Name) ? s.Name : s.LocalPeer.IsValid ? $"{s.StartMode}, peer {s.LocalPeer.Id}" : s.StartMode.ToString();
            Line($"<b>{name}</b>", "");

            s.GetConnections(_connections);
            float inKBps = 0f, outKBps = 0f, rtt = 0f, jitter = 0f, inLoss = 0f, outLoss = 0f;
            foreach (var (peer, _) in _connections)
            {
                NetworkPeerStats st = s.GetStats(peer);
                inKBps  += st.InKBps;
                outKBps += st.OutKBps;
                if (st.RttMs >= rtt)
                {
                    rtt    = st.RttMs;
                    jitter = st.JitterMs;
                }

                inLoss  = Mathf.Max(inLoss, st.InPacketLoss * 100f);
                outLoss = Mathf.Max(outLoss, st.OutPacketLoss * 100f);
            }

            if (_connections.Count == 0)
                Line("Connections", s.IsServer ? "none yet" : "not connected");
            else
            {
                if (_connections.Count > 1)
                    Line("Connections", $"{_connections.Count}, worst shown");
                Line("RTT", $"{Coloured(rtt, _slowRttMs, _badRttMs, "F0")} ms ± {jitter:F0}");
                Line("In", $"{inKBps:F1} KB/s");
                Line("Out", $"{outKBps:F1} KB/s");
                Line("In Loss", $"{Coloured(inLoss, _someLossPercent, _badLossPercent, "F1")} %");
                Line("Out Loss", $"{Coloured(outLoss, _someLossPercent, _badLossPercent, "F1")} %");
            }

            Line("Players", s.PlayerCount.ToString());
            Line("Tick", s.Tick.Value.ToString());

            NetworkMonitor monitor = s.Monitor;
            float          budget  = s.FixedDeltaTime * 1000f;
            Line("Tick Time", $"{Coloured(monitor.TickTime.Average * 1000f, budget * 0.5f, budget, "F2")} ms, max {Coloured(monitor.TickTime.Max * 1000f, budget * 0.5f, budget, "F2")} ms");
            if (!s.IsSessionHost && monitor.ServerTickTime.Count > 0)
                Line("Server Tick Time", $"{Coloured(monitor.ServerTickTime.Max * 1000f, budget * 0.5f, budget, "F2")} ms");
            if (s.HasPrediction)
                Line("Resims", $"{monitor.Resimulations.Average:F1} avg, {monitor.Resimulations.Max:F0} max");
            Line("Delta Time", $"{Time.unscaledDeltaTime * 1000f:F1} ms");
            if (_showProfilerStats && monitor.EnableProfiling)
                DescribeProfilers(s, monitor);
        }

        private void DescribeProfilers(NetworkSandbox s, NetworkMonitor monitor)
        {
            Profiler("Update", monitor.UpdateEntryPoint);
            Profiler("Receive", monitor.ReceiveProfiler);
            Profiler("NetworkUpdate", monitor.UpdateProfiler);
            Profiler("Ticks", monitor.TickProfiler);
            Profiler("NetworkFixedUpdate", monitor.FixedUpdateProfiler);
            Profiler("Physics", monitor.PhysicsProfiler);
            Profiler("GameEngineIntoNetcode", monitor.GameEngineIntoNetcodeProfiler);
            Profiler("Process Changes", monitor.ProcessStateChangesProfiler);
            if (s.HasPrediction)
                Profiler("Resimulate", monitor.ResimulateProfiler);
            Profiler("NetcodeIntoGameEngine", monitor.NetcodeIntoGameEngineProfiler);
            Profiler("Send", monitor.SendProfiler);
            if (s.Recorder.IsRecording)
                Profiler("Replay Write", monitor.WriteReplayProfiler);
            Profiler("Render", monitor.RenderEntryPoint);
            Profiler("OnChanged", monitor.OnChangedProfiler);
            Profiler("NetworkRender", monitor.RenderProfiler);
        }

        private void Profiler(string label, NetickProfiler profiler) => Line(label, $"{profiler.Stats.Average:F2} ms, max {profiler.Stats.Max:F2} ms");

        private static string Coloured(float value, float warn, float bad, string format)
        {
            string text = value.ToString(format);
            return value >= bad ? $"<color=#ff5050>{text}</color>" : value >= warn ? $"<color=#ffd040>{text}</color>" : text;
        }
    }
}
