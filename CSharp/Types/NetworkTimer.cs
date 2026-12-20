using System;
using System.Runtime.CompilerServices;

namespace Netick
{
    /// <summary>A timer for gameplay, kept in networked state: a cooldown, a respawn, a buff. It holds the tick it ends
    /// at, so it costs nothing while it runs and rolls back with the rest of the state under prediction. <c>default</c>
    /// is a timer that never started, as is a fresh or reset object's; assign it to stop one.</summary>
    [Serializable]
    public readonly struct NetworkTimer : IEquatable<NetworkTimer>
    {
        private readonly int _end;   // the tick it ends at, plus one: 0 = never started

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NetworkTimer(Tick end) => _end = end.Value + 1;

        /// <summary>A timer started at <paramref name="now"/> that ends <paramref name="ticks"/> ticks later.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkTimer Start(Tick now, int ticks) => new NetworkTimer(now + Math.Max(0, ticks));

        /// <summary>A timer started at <paramref name="now"/> that ends after <paramref name="seconds"/>,
        /// rounded up to whole ticks so it never ends early.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NetworkTimer Start(Tick now, float seconds, float tickRate) => Start(now, Ticks(seconds, tickRate));

        /// <summary>Whole ticks that cover <paramref name="seconds"/>: a duration within a thousandth of a
        /// tick of a whole count is that count, so 0.1 s at 60 Hz is 6 ticks, not 7.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Ticks(float seconds, float tickRate)
        {
            double ticks = Math.Ceiling(seconds * (double)tickRate - 0.001);
            if (!(ticks > 0.0))
                return 0;
            return ticks >= int.MaxValue ? int.MaxValue : (int)ticks;
        }

        /// <summary>The tick it ends at; <see cref="Tick.Invalid"/> for one never started.</summary>
        public Tick TargetTick { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new Tick(_end - 1); }

        /// <summary>It was started: it is running or has ended.</summary>
        public bool IsStarted { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _end != 0; }

        /// <summary>It was started and <paramref name="now"/>, a tick or a moment between two, is before its end.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsRunning(double now) => _end != 0 && now < _end - 1;

        /// <summary>Ticks left until its end, fractional for a moment between ticks; 0 once it has ended or if it never started.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double RemainingTicks(double now) => IsRunning(now) ? _end - 1 - now : 0;

        /// <summary>Ticks since its end; 0 while it runs or if it never started.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public double ElapsedTicks(double now) => _end != 0 ? Math.Max(0, now - (_end - 1)) : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool            Equals(NetworkTimer other) => _end == other._end;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool   Equals(object obj)         => obj is NetworkTimer other && Equals(other);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int    GetHashCode()              => _end;
        public override string ToString()                 => _end == 0 ? "not started" : $"ends at {TargetTick}";
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(NetworkTimer a, NetworkTimer b) => a._end == b._end;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(NetworkTimer a, NetworkTimer b) => a._end != b._end;
    }
}
