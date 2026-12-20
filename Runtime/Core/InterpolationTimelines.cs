using System;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    /// <summary>A timeline this peer draws between two ticks: the sandbox's <see cref="LocalInterpolation"/> or <see cref="RemoteInterpolation"/>.</summary>
    public abstract class Interpolation
    {
        private protected readonly NetworkSandbox Sandbox;

        private protected Interpolation(NetworkSandbox sandbox) => Sandbox = sandbox;

        /// <summary>The older of the two ticks shown between.</summary>
        public abstract Tick From { get; }

        /// <summary>The newer of the two ticks shown between.</summary>
        public abstract Tick To { get; }

        /// <summary>How far the moment shown is from <see cref="From"/> to <see cref="To"/>, 0 to 1.</summary>
        public abstract float Alpha { get; }

        /// <summary>There are two ticks to show between. False: draw the live state.</summary>
        public abstract bool HasSnapshots { get; }

        /// <summary>The moment shown, in seconds on this timeline's clock.</summary>
        public abstract double TimeAsDouble { get; }

        public float Time { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (float)TimeAsDouble; }

        /// <summary>This timeline as <paramref name="obj"/> is drawn on it: the same for every object locally, the object's own remotely.</summary>
        public abstract ObjectInterpolation For(NetworkObject obj);
    }

    /// <summary>This peer's own simulation: the last two ticks at <see cref="NetworkSandbox.LocalAlpha"/>. What it owns or predicts is drawn on it.</summary>
    public sealed class LocalInterpolation : Interpolation
    {
        internal LocalInterpolation(NetworkSandbox sandbox) : base(sandbox) { }

        public override Tick   From         { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox.Tick - 1; }
        public override Tick   To           { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox.Tick; }
        public override float  Alpha        { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox.LocalAlpha; }
        public override bool   HasSnapshots { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox.IsRunning && Sandbox.HasWorld; }
        public override double TimeAsDouble { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Sandbox.NetworkTimeAsDouble; }

        public override ObjectInterpolation For(NetworkObject obj)
        {
            if (obj is null || !ReferenceEquals(obj.Sandbox, Sandbox) || !HasSnapshots)
                return ObjectInterpolation.None;
            float alpha = Sandbox.LocalAlpha;
            Tick  tick  = Sandbox.Tick;
            return new ObjectInterpolation(tick - 1, tick, alpha, Sandbox.IsRendering ? tick.Value - 1 + alpha : tick.Value, obj, remote: false);
        }
    }

    /// <summary>On a client of a host-client session, the server's state as the client draws it. An object with a sync divisor, or whose state
    /// owner is a client, is drawn on a timeline of its own: <see cref="For"/>. A server or a peer-to-peer peer has no snapshots here.</summary>
    public sealed class RemoteInterpolation : Interpolation
    {
        internal RemoteInterpolation(NetworkSandbox sandbox) : base(sandbox) { }

        public override Tick   From         { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Bracket(out NetickInterp it) ? it.FromTick : Tick.Invalid; }
        public override Tick   To           { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Bracket(out NetickInterp it) ? it.ToTick : Tick.Invalid; }
        public override float  Alpha        { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Bracket(out NetickInterp it) ? it.Alpha : 0f; }
        public override bool   HasSnapshots { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Bracket(out _); }
        public override double TimeAsDouble { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Bracket(out NetickInterp it) ? Shown(it) * Sandbox.FixedDeltaTime : 0d; }

        /// <summary>Seconds the moment shown trails the newest server state this client holds; 0 without snapshots.</summary>
        public float BufferTime
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                Tick newest = Bracket(out NetickInterp it) ? Sandbox.World.ConnectionTick(Sandbox.ServerConnection) : Tick.Invalid;
                return newest.IsValid ? (float)Math.Max(0d, newest.Value - Shown(it)) / Sandbox.TickRate : 0f;
            }
        }

        /// <summary>The object's own: its state owner's clock, further back at a sync divisor. One native call; the core refuses an entity this
        /// peer owns, an invalid one, and a timeline not yet started.</summary>
        public override ObjectInterpolation For(NetworkObject obj)
        {
            if (obj is null || !ReferenceEquals(obj.Sandbox, Sandbox) || !Sandbox.HasWorld || obj.CachedStateOwner
                || !Sandbox.World.TryInterpolate(obj.Entity, out NetickInterp it, NetickInterpSource.Remote))
                return ObjectInterpolation.None;
            return new ObjectInterpolation(it.FromTick, it.ToTick, it.Alpha, Shown(it), obj, remote: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Bracket(out NetickInterp it)
        {
            it = default;
            long conn = Sandbox.HasWorld ? Sandbox.ServerConnection : NetickWorld.InvalidConnection;
            return conn != NetickWorld.InvalidConnection && Sandbox.World.TryInterpolateConnection(conn, out it);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double Shown(in NetickInterp it) => it.FromTick.Value + it.Alpha * (double)(it.ToTick - it.FromTick);
    }

    /// <summary>A timeline as one object is drawn on it, from <see cref="Interpolation.For"/>: taken when it is made.</summary>
    public readonly struct ObjectInterpolation
    {
        /// <summary>The older of the two ticks shown between, on the timeline's clock.</summary>
        public readonly Tick From;

        /// <summary>The newer of the two ticks shown between.</summary>
        public readonly Tick To;

        /// <summary>How far the moment shown is from <see cref="From"/> to <see cref="To"/>, 0 to 1.</summary>
        public readonly float Alpha;

        /// <summary>The object is on this timeline. Remotely, false where this peer owns it and before playback starts.</summary>
        public readonly bool HasSnapshots;

        private readonly double        _ticks;
        private readonly NetworkObject _obj;
        private readonly bool          _remote;

        internal static ObjectInterpolation None { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new(Tick.Invalid, Tick.Invalid, 0f, 0d, null, false); }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ObjectInterpolation(Tick from, Tick to, float alpha, double ticks, NetworkObject obj, bool remote)
            => (From, To, Alpha, HasSnapshots, _ticks, _obj, _remote) = (from, to, alpha, obj is not null, ticks, obj, remote);

        /// <summary>Seconds the moment shown trails the newest state held from the object's source, looked up when read; 0 locally.</summary>
        public float BufferTime
        {
            get
            {
                if (!HasSnapshots || !_remote)
                    return 0f;
                NetworkSandbox sandbox = _obj?.Sandbox;
                if (sandbox == null || !sandbox.HasWorld)
                    return 0f;
                long source = sandbox.SourceConnection(_obj.StateOwner.Native);
                Tick newest = source != NetickWorld.InvalidConnection ? sandbox.World.ConnectionTick(source) : Tick.Invalid;
                return newest.IsValid ? (float)Math.Max(0d, newest.Value - _ticks) / sandbox.TickRate : 0f;
            }
        }

        /// <summary>The moment shown, in seconds on the timeline's clock; 0 without snapshots.</summary>
        public double TimeAsDouble { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => HasSnapshots && _obj?.Sandbox is { } sandbox ? _ticks * sandbox.FixedDeltaTime : 0d; }

        public float Time { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (float)TimeAsDouble; }

        // The moment shown, in ticks; read only with HasSnapshots.
        internal double Ticks { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _ticks; }
    }
}
