using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    // Input rings: ordinary entities, one per input type per peer, read by predicting clients and authoritative peers
    // alike. FetchInput maps an input owner and type to its ring and reads CurrentSimTick's row.
    internal sealed partial class Simulation
    {
        // Ring depth: the ticks a client predicts, a second for input delay, and the tick being simulated.
        internal int InputRingTicks { get; private set; } = 64;

        internal int MaxInputDelayTicks => InputRingTicks - 1 - _maxPredictedTicks;

        /// <summary>Size prediction and input rings for <paramref name="tickRate"/>; <paramref name="maxPredictedTicks"/> 0 means a second.</summary>
        internal void TakeSessionRate(float tickRate, int maxPredictedTicks)
        {
            int second = Math.Max(1, (int)Math.Round(tickRate));
            _maxPredictedTicks = maxPredictedTicks > 0 ? maxPredictedTicks : second;
            InputRingTicks     = _maxPredictedTicks + second;
        }

        internal int LocalPlayers = 1;

        /// <summary>This peer's input of one type: ring, staged rows per local player, and delay bookkeeping. A delayed
        /// sample lands that many ticks later; when the delay shrinks, written ticks keep their input and colliding
        /// samples drop.</summary>
        internal sealed class LocalInput
        {
            public NetickEntityId Entity;
            public int            Type, RowBytes;
            public bool           Staged;

            private NativeBytes _stage;
            private int         _delay;
            private Tick        _through, _keepThrough;   // the newest tick written; ticks a shorter delay must not rewrite

            public void Create(NetickWorld world, int type, int rowBytes, int players, int ringTicks, int group)
            {
                (Type, RowBytes, Staged, _delay) = (type, (rowBytes + 3) & ~3, false, 0);
                _through                         = _keepThrough = Tick.Invalid;
                Entity                           = world.CreateInput(RowBytes, players, ringTicks, type, group);
                _stage.Resize(RowBytes * players).Clear();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Span<byte> Row(int player) => _stage.Span.Slice(player * RowBytes, RowBytes);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void ClearStage() => _stage.Span.Clear();

            public void Write(NetickWorld world, Tick tick, int delay, int ringTicks)
            {
                Staged = false;
                if (delay < _delay)
                    _keepThrough = _through;
                _delay = delay;
                Tick at = tick + delay;
                if (_keepThrough.IsValid)
                {
                    int behind = _keepThrough - at;
                    if (behind >= 0 && behind < ringTicks)
                        return;
                    _keepThrough = Tick.Invalid;
                }

                world.WriteInput(Entity, at, _stage.Span);
                _through = at;
            }

            public void Free() => _stage.Free();
        }

        private struct InputRing
        {
            public NetickEntityId Entity;
            public int            RowBytes;
        }

        private readonly List<LocalInput>            _localInputs = new();
        private readonly Dictionary<long, InputRing> _inputRings  = new();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long RingKey(uint peer, int type) => ((long)peer << 32) | (uint)type;

        private LocalInput StagedInput(int type)
        {
            for (int i = 0; i < _localInputs.Count; i++)
                if (_localInputs[i].Type == type)
                    return _localInputs[i];
            return null;
        }

        internal unsafe void SetLocalInput<T>(in T input, int player) where T : unmanaged, INetworkInput
        {
            LocalInput li = LocalInputFor<T>(player);
            fixed (byte* row = li.Row(player))
                *(T*)row = input;
            li.Staged = true;
        }

        internal unsafe T GetLocalInput<T>(int player) where T : unmanaged, INetworkInput
        {
            CheckPlayer(player);
            LocalInput li = StagedInput(EntityTypes.Input<T>.Id);
            if (li == null)
                return default;
            fixed (byte* row = li.Row(player))
                return *(T*)row;
        }

        /// <summary><paramref name="peer"/>'s T input at CurrentSimTick, row width from T (so ringless servers read clients'). False without a ring
        /// or a row by this tick; <paramref name="duplicated"/>: an earlier tick's row, held.</summary>
        internal unsafe bool TryFetchInputFor<T>(uint peer, int player, out T input, out bool duplicated) where T : unmanaged, INetworkInput
        {
            (input, duplicated) = (default, false);
            long key = RingKey(peer, EntityTypes.Input<T>.Id);
            if (!_inputRings.TryGetValue(key, out InputRing ring))
                return false;
            int words = (sizeof(T) + 3) / 4;
            int known = ring.RowBytes;
            if (known <= 0)
            {
                known = World.InputRowBytes(ring.Entity);
                if (known <= 0)
                    return false;
                _inputRings[key] = new InputRing { Entity = ring.Entity, RowBytes = known };
            }

            if (!World.TryFetchInput(ring.Entity, CurrentSimTick, player, words * 4, known, out ReadOnlySpan<byte> row, out duplicated))
                return false;
            fixed (byte* p = row)
                input = *(T*)p;
            return true;
        }

        internal bool TryFetchInput<T>(NetworkObject o, int player, out T input, out bool duplicated) where T : unmanaged, INetworkInput
        {
            int source = o.CachedStateOwner && _sb.StartMode == NetworkStartMode.Peer ? (int)_sb.Self : o.InputOwner;
            if (source >= 0)
                return TryFetchInputFor((uint)source, player, out input, out duplicated);
            (input, duplicated) = (default, false);
            return false;
        }

        /// <summary>Write each staged row into its ring at <paramref name="tick"/>: once per tick, NOT in resimulation.</summary>
        internal void WriteStagedInput(Tick tick)
        {
            if (!_sb.InputEnabled)
                foreach (LocalInput li in _localInputs)
                {
                    li.ClearStage();
                    li.Staged = true;
                }

            int delay = _sb.InputDelayTicks;
            foreach (LocalInput li in _localInputs)
                if (li.Staged && World.IsValidEntity(li.Entity))
                    li.Write(World, tick, delay, InputRingTicks);
            if (_rewind != null && _rewind.Staged && World.IsValidEntity(_rewind.Entity))
                _rewind.Write(World, tick, delay, InputRingTicks);
        }

        private void ClearStagedInput()
        {
            foreach (LocalInput li in _localInputs)
                li.ClearStage();
        }

        internal void ReleaseInputs()
        {
            foreach (LocalInput li in _localInputs)
                li.Free();
            _localInputs.Clear();
            _inputRings.Clear();
            _rewind?.Free();
            _rewind = null;
            _rewindClamps.Clear();
        }

        // Rewind contexts: each tick's row is what this peer drew when it sampled that tick's input.

        private struct RewindClamp
        {
            public Tick          At;
            public RewindContext Context;
        }

        private LocalInput                             _rewind;
        private readonly Dictionary<uint, RewindClamp> _rewindClamps = new();

        internal unsafe void StageRewindContext()
        {
            Interpolation shown = _sb.IsServer ? _sb.LocalInterpolation : _sb.RemoteInterpolation;
            if (!shown.HasSnapshots)
                return;
            if (_rewind == null || !World.IsValidEntity(_rewind.Entity))
            {
                int type = EntityTypes.Input<RewindInput>.Id;
                (_rewind ??= new LocalInput()).Create(World, type, sizeof(RewindInput), LocalPlayers, InputRingTicks, _sb.InputGroup);
                _inputRings[RingKey(_sb.Self, type)] = new InputRing { Entity = _rewind.Entity, RowBytes = _rewind.RowBytes };
            }

            fixed (byte* row = _rewind.Row(0))
                *(RewindInput*)row = new RewindInput { From = shown.From, To = shown.To, Alpha = RewindInput.PackAlpha(shown.Alpha, _sb.AlphaPrecision) };
            _rewind.Staged = true;
        }

        /// <summary><paramref name="peer"/>'s rewind context at CurrentSimTick. A server keeps it within the ticks it can rewind, before this one,
        /// and never earlier than the last it gave.</summary>
        internal bool TryGetRewindContext(uint peer, out RewindContext context)
        {
            context = default;
            if (!_sb.LagCompensation || !TryFetchInputFor(peer, 0, out RewindInput row, out _))
                return false;
            float alpha = RewindInput.UnpackAlpha(row.Alpha, _sb.AlphaPrecision);
            context = new RewindContext { From = row.From, To = row.To, Alpha = float.IsFinite(alpha) ? Math.Clamp(alpha, 0f, 1f) : 0f };
            if (!_sb.IsServer)
                return true;
            Tick now = CurrentSimTick;
            bool had = _rewindClamps.TryGetValue(peer, out RewindClamp last);
            if (had && last.At == now)
            {
                context = last.Context;
                return true;
            }

            Tick oldest = now - _sb.MaxRewindTicks, newest = now - 1;
            context.To          = ClampRewind(had ? Math.Max(context.To, last.Context.To) : context.To, oldest, newest);
            context.From        = ClampRewind(had ? Math.Max(context.From, last.Context.From) : context.From, oldest, context.To);
            _rewindClamps[peer] = new RewindClamp { At = now, Context = context };
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Tick ClampRewind(int tick, Tick oldest, Tick newest) => Math.Min(Math.Max(tick, oldest), newest);

        private unsafe LocalInput LocalInputFor<T>(int player) where T : unmanaged, INetworkInput
        {
            CheckPlayer(player);
            int        type = EntityTypes.Input<T>.Id;
            LocalInput li   = StagedInput(type);
            if (li != null && World.IsValidEntity(li.Entity))
                return li;
            if (li == null)
                _localInputs.Add(li = new LocalInput());
            li.Create(World, type, sizeof(T), LocalPlayers, InputRingTicks, _sb.InputGroup);
            _inputRings[RingKey(_sb.Self, type)] = new InputRing { Entity = li.Entity, RowBytes = li.RowBytes };
            return li;
        }

        private void CheckPlayer(int player)
        {
            if ((uint)player >= (uint)LocalPlayers)
                throw new ArgumentOutOfRangeException(nameof(player), $"This sandbox sends input for {LocalPlayers} local player(s).");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RememberInputRing(in NetickEvent ev) => _inputRings[RingKey(ev.NetId.BirthPeer, ev.EntityType)] = new InputRing { Entity = ev.Entity };

        private void ForgetInputRing(in NetickEvent ev)
        {
            long key = RingKey(ev.NetId.BirthPeer, ev.EntityType);
            if (EntityTypes.IsInput(ev.EntityType) && _inputRings.TryGetValue(key, out InputRing ring) && ring.Entity.Equals(ev.Entity))
            {
                _inputRings.Remove(key);
                if (ev.EntityType == EntityTypes.Input<RewindInput>.Id)
                    _rewindClamps.Remove(ev.NetId.BirthPeer);
            }
        }

        // Host migration adopts every entity the old host owned (transferAll), which pulls in its input rings too.
        // Drop them so they neither linger as stale rings nor collide with the returning peer's new input rings.
        internal void DestroyAdoptedInputsOf(uint peer)
        {
            if (peer == _sb.Self)
                return;
            foreach (int type in EntityTypes.AllInputs)
            {
                long key = RingKey(peer, type);
                if (!_inputRings.TryGetValue(key, out InputRing ring))
                    continue;
                if (World.IsValidEntity(ring.Entity) && World.IsStateOwner(ring.Entity))
                {
                    World.DestroyEntity(ring.Entity);
                    _inputRings.Remove(key);
                    if (type == EntityTypes.Input<RewindInput>.Id)
                        _rewindClamps.Remove(peer);
                }
            }
        }
    }
}
