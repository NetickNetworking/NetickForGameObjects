using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Unity.Profiling;

namespace Netick.Unity
{
    /// <summary>One part of a sandbox's frame. The Unity Profiler shows it in the editor and in development
    /// builds. While <see cref="NetworkMonitor.EnableProfiling"/> is on it is timed as well, in any build.</summary>
    public sealed class NetickProfiler
    {
        internal readonly struct Scope : IDisposable
        {
            private readonly NetickProfiler _profiler;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal Scope(NetickProfiler profiler)
            {
                _profiler = profiler;
                profiler.Begin();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Dispose() => _profiler?.End();
        }

        private readonly NetworkMonitor _monitor;
        private readonly ProfilerMarker _marker;
        private long                    _began, _spent;
        private bool                    _ran;

        internal NetickProfiler(NetworkMonitor monitor, string name, int window)
        {
            _monitor = monitor;
            _marker  = new ProfilerMarker(ProfilerCategory.Scripts, name);
            Name     = name;
            Stats    = new FloatStats(window);
        }

        /// <summary>Its name in the Unity Profiler.</summary>
        public string Name { get; }

        /// <summary>The milliseconds it took in the last frame it ran in, over every time it ran there.</summary>
        public float Time { get; private set; }

        /// <summary><see cref="Time"/> over the last frames it ran in.</summary>
        public FloatStats Stats { get; }

        /// <summary>Called when a timed run begins and ends, to hand it to another profiler.</summary>
        public event Action OnStarted, OnEnded;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Scope Auto() => new Scope(this);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Begin()
        {
            _marker.Begin();
            if (_monitor.IsTiming)
                BeginTimed();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void End()
        {
            if (_monitor.IsTiming)
                EndTimed();
            _marker.End();
        }

        private void BeginTimed()
        {
            Raise(OnStarted);
            _began = Stopwatch.GetTimestamp();
        }

        private void EndTimed()
        {
            _spent += Stopwatch.GetTimestamp() - _began;
            _ran   = true;
            Raise(OnEnded);
        }

        private static void Raise(Action handler)
        {
            try
            {
                handler?.Invoke();
            }
            catch (Exception e)
            {
                NetickLogger.LogException(e);
            }
        }

        internal void EndFrame()
        {
            if (!_ran)
                return;
            Time = (float)(_spent * 1000.0 / Stopwatch.Frequency);
            Stats.Add(Time);
            _spent = 0;
            _ran   = false;
        }

        internal void Clear()
        {
            Time   = 0f;
            _spent = 0;
            _ran   = false;
            Stats.Clear();
        }
    }

    /// <summary>Running figures about a sandbox (<see cref="NetworkSandbox.Monitor"/>), each over about the last
    /// second: how hard it and its session host work, how much a predicting client resimulates, and what each part of
    /// its frame takes.</summary>
    public sealed class NetworkMonitor
    {
        private readonly NetworkSandbox   _sandbox;
        private readonly FloatStats       _serverTickTime;
        private readonly NetickProfiler[] _profilers;

        internal NetworkMonitor(NetworkSandbox sandbox, int window, bool profile)
        {
            _sandbox        = sandbox;
            EnableProfiling = profile;
            TickTime        = new FloatStats(window);
            Resimulations   = new FloatStats(window);
            _serverTickTime = new FloatStats(window);
            RttMs           = new FloatStats(window);
            JitterMs        = new FloatStats(window);
            InPacketLoss    = new FloatStats(window);
            OutPacketLoss   = new FloatStats(window);
            InKBps          = new FloatStats(window);
            OutKBps         = new FloatStats(window);
            _profilers      = new[]
            {
                UpdateEntryPoint              = new NetickProfiler(this, $"{sandbox.Name}:UpdateEntryPoint", window),
                ReceiveProfiler               = new NetickProfiler(this, "NetworkReceive", window),
                SendProfiler                  = new NetickProfiler(this, "NetworkSend", window),
                TickProfiler                  = new NetickProfiler(this, "NetworkTick", window),
                ProcessStateChangesProfiler   = new NetickProfiler(this, "NetworkProcessChanges", window),
                WriteReplayProfiler           = new NetickProfiler(this, "NetworkWriteReplay", window),
                GameEngineIntoNetcodeProfiler = new NetickProfiler(this, "GameEngineIntoNetcode:Callbacks", window),
                NetcodeIntoGameEngineProfiler = new NetickProfiler(this, "NetcodeIntoGameEngine:Callbacks", window),
                ResimulateProfiler            = new NetickProfiler(this, "Resimulate:NetworkFixedUpdate:Callbacks", window),
                UpdateProfiler                = new NetickProfiler(this, "NetworkUpdate:Callbacks", window),
                FixedUpdateProfiler           = new NetickProfiler(this, "NetworkFixedUpdate:Callbacks", window),
                PhysicsProfiler               = new NetickProfiler(this, "NetworkPhysics", window),
                RenderEntryPoint              = new NetickProfiler(this, $"{sandbox.Name}:RenderEntryPoint", window),
                OnChangedProfiler             = new NetickProfiler(this, "OnChanged:Callbacks", window),
                RenderProfiler                = new NetickProfiler(this, "NetworkRender:Callbacks", window),
            };
        }

        /// <summary>Seconds this sandbox spends per tick: a frame's network work (receiving, its callbacks and
        /// simulation, sending) over the ticks it ran. At <see cref="NetworkSandbox.FixedDeltaTime"/> or more it
        /// cannot keep up, and the simulation falls behind real time.</summary>
        public FloatStats TickTime { get; }

        /// <summary><see cref="TickTime"/> of the session host as each packet of its state reports it, one sample
        /// for each tick of that state that arrives: on a client, the server's. The session host reads its own.</summary>
        public FloatStats ServerTickTime => _sandbox.IsSessionHost ? TickTime : _serverTickTime;

        /// <summary>Ticks a predicting client resimulated each frame; empty on other peers.</summary>
        public FloatStats Resimulations { get; }

        /// <summary>RTT to the session host in milliseconds, sampled as its state arrives; empty on the session host.</summary>
        public FloatStats RttMs { get; }

        /// <summary>RTT jitter to the session host in milliseconds; empty on the session host.</summary>
        public FloatStats JitterMs { get; }

        /// <summary>0 to 1: incoming packet loss from the session host; empty on the session host.</summary>
        public FloatStats InPacketLoss { get; }

        /// <summary>0 to 1: outgoing packet loss to the session host; empty on the session host.</summary>
        public FloatStats OutPacketLoss { get; }

        /// <summary>Incoming traffic across every connection in kilobytes per second, sampled each tick frame while connected.</summary>
        public FloatStats InKBps { get; }

        /// <summary>Outgoing traffic across every connection in kilobytes per second, sampled each tick frame while connected.</summary>
        public FloatStats OutKBps { get; }

        /// <summary>The profilers below are timed, and the Unity Profiler shows each behaviour type's
        /// NetworkFixedUpdate, NetworkUpdate and NetworkRender. From the settings; a change takes effect from the
        /// next frame. Timing costs a little in every frame.</summary>
        public bool EnableProfiling { get; set; }

        /// <summary>The frame's network work, all of it but the render (<see cref="RenderEntryPoint"/>).</summary>
        public NetickProfiler UpdateEntryPoint { get; }

        /// <summary>Taking in what the transport received.</summary>
        public NetickProfiler ReceiveProfiler { get; }

        /// <summary>Handing the frame's packets to the transport.</summary>
        public NetickProfiler SendProfiler { get; }

        /// <summary>The new ticks of the frame, without those a client resimulates.</summary>
        public NetickProfiler TickProfiler { get; }

        /// <summary>Finding what the ticks changed and writing it into packets.</summary>
        public NetickProfiler ProcessStateChangesProfiler { get; }

        /// <summary>Recording, while a recording or a broadcast runs.</summary>
        public NetickProfiler WriteReplayProfiler { get; }

        /// <summary>Every GameEngineIntoNetcode: what the engine moved, taken into state. A resimulated tick's counts
        /// as resimulation.</summary>
        public NetickProfiler GameEngineIntoNetcodeProfiler { get; }

        /// <summary>Every NetcodeIntoGameEngine: state put into the engine, after a client's rollback and at the end of the
        /// frame.</summary>
        public NetickProfiler NetcodeIntoGameEngineProfiler { get; }

        /// <summary>The ticks a predicting client resimulates: their NetworkFixedUpdate, physics and
        /// GameEngineIntoNetcode.</summary>
        public NetickProfiler ResimulateProfiler { get; }

        /// <summary>Every NetworkUpdate.</summary>
        public NetickProfiler UpdateProfiler { get; }

        /// <summary>Every NetworkFixedUpdate of the new ticks.</summary>
        public NetickProfiler FixedUpdateProfiler { get; }

        /// <summary>Stepping the sandbox's physics scene, in a tick a client resimulates too.</summary>
        public NetickProfiler PhysicsProfiler { get; }

        /// <summary>The frame's render: <see cref="OnChangedProfiler"/> and <see cref="RenderProfiler"/>.</summary>
        public NetickProfiler RenderEntryPoint { get; }

        /// <summary>Finding what changed and every [OnChanged] callback.</summary>
        public NetickProfiler OnChangedProfiler { get; }

        /// <summary>Every NetworkRender, with the interpolation of the [Smooth] properties it reads.</summary>
        public NetickProfiler RenderProfiler { get; }

        internal bool IsTiming { get; private set; }

        internal void BeginFrame()
        {
            if (IsTiming)
                for (int i = 0; i < _profilers.Length; i++)
                    if (EnableProfiling)
                        _profilers[i].EndFrame();
                    else
                        _profilers[i].Clear();
            IsTiming = EnableProfiling;
        }

        internal void HostReported(in NetickConnectionStats stats, float tickRate)
        {
            float msPerTick = 1000f / tickRate;
            _serverTickTime.Add(stats.RemoteTickSeconds);
            RttMs.Add(stats.RttTicks * msPerTick);
            JitterMs.Add(stats.RttJitterTicks * msPerTick);
            InPacketLoss.Add(stats.InLoss);
            OutPacketLoss.Add(stats.OutLoss);
        }

        internal void TrafficReported(float inKBps, float outKBps)
        {
            InKBps.Add(inKBps);
            OutKBps.Add(outKBps);
        }

        internal void ClearConnectionStats()
        {
            _serverTickTime.Clear();
            RttMs.Clear();
            JitterMs.Clear();
            InPacketLoss.Clear();
            OutPacketLoss.Clear();
            InKBps.Clear();
            OutKBps.Clear();
        }
    }
}
