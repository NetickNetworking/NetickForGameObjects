using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    // Client prediction and reconciliation, a mode of the loop in Simulation.cs.
    internal sealed partial class Simulation
    {
        private bool _predictEnabled;
        private Tick _predictedThrough = Tick.Invalid;

        internal bool IsResimulating { get; private set; }

        internal int ResimulationCount { get; private set; }
        internal int ResimulationStep  { get; private set; }
        private int  _maxPredictedTicks;
        private bool _predicting;
        private long _pacerConn;
        private bool _pastWindow;
        private bool _ranOn;

        private readonly List<NetworkObject> _resimulated = new();

        private readonly ExecutionList _resimExec;

        internal bool HasPrediction          => _predicting;
        internal bool IsPredicting           => _predicting && !_pastWindow;
        internal int  ResimulatedObjectCount => _resimulated.Count;

        internal void OnConnected(long slot)
        {
            if (!_predictEnabled)
                return;
            (_pacerConn, _predicting, _reconciledAuth, _predictedThrough) = (slot, true, Tick.Invalid, Tick.Invalid);
            foreach (NetickBehaviour b in _attached)
                _resimExec.Add(b);
            for (int i = 0; i < _objects.Length; i++)
                if (_objects[i] is { } o)
                    RefreshPredictedByAll(o);
        }

        private void JoinResim(NetworkObject o)
        {
            if (o.ResimIndex >= 0)
                return;
            o.ResimIndex = _resimulated.Count;
            _resimulated.Add(o);
            if (o.Runs)
                _resimExec.Add(o);
            QueueApply(o);   // its engine shows the remote timeline until now: the first resimulation starts on state
            if (o.ErrorBaselineFrame != _frameId)
                o.ErrorMeasuredFrame = _frameId;   // what it showed was no prediction, so it has no error to measure
        }

        // Swap removal: a loop that removes while walking the set must walk it backwards.
        private void LeaveResim(NetworkObject o)
        {
            int i = o.ResimIndex;
            if (i < 0)
                return;
            _resimulated.SwapRemoveAt(i).ResimIndex = i;
            o.ResimIndex                            = -1;
            _resimExec.Remove(o);
            QueueParentChecks(o);
        }

        private bool _inPredictedTicks;

        internal bool PredictsParentOf(NetworkObject o) => _inPredictedTicks && o.ResimIndex >= 0;

        internal void RefreshPredictedByAll(NetworkObject o)
        {
            bool now = _predicting && o.Alive && !o.CachedStateOwner && o.PredictionMode == NetworkPredictionMode.Everyone;
            if (now == o.PredictedByAll)
                return;
            o.PredictedByAll = now;
            if (now)
                JoinResim(o);
            else if (!o.CachedInputOwner && !o.SpawnPredictionParticipant)
                LeaveResim(o);
            WakeSmooth(o);
        }

        /// <summary>Put an object in or out of the loop; out, nothing runs per tick or frame, but its life, state, callbacks and RPCs go on.</summary>
        internal void SetInLoop(NetworkObject o, bool inLoop)
        {
            if (o == null || o.IsInNetworkLoop == inLoop || !o.Alive || o.Retiring)
                return;
            o.IsInNetworkLoop = inLoop;
            RefreshExecution(o);
            if (inLoop)
                WakeSmooth(o);
        }

        /// <summary>Promotion to host: drop prediction, as this peer now AUTHORS what it predicted. Input stays: it now reads its clients'.</summary>
        internal void DetachPrediction()
        {
            // A host never predicts: a client dialing it must not re-arm this. No prediction is left to measure an error against.
            _predicting       = _predictEnabled = _pastWindow = false;
            _predictedThrough = _resimTarget = _errBaseTick = _reconciledAuth = Tick.Invalid;
            ClearResim();
            // DISCARD pending local writes unreverted: we author these entities now (the core skips owned entries too).
            while (World.PollLocalWrite(out _))
            { }
        }

        /// <summary>Input owner changed: refresh the flag on EVERY peer; on a predicting client, the ONLY thing that resizes the resim set. It follows
        /// Spawned, so it also catches an entity arriving driven.</summary>
        internal void OnInputOwnerChanged(NetworkObject o, NetworkPlayerId prevInputOwner, NetworkPlayerId newInputOwner)
        {
            _sb.TrackInputOwner(o, prevInputOwner, newInputOwner);
            bool mineNow  = _sb.IsLocalPeer(newInputOwner);
            bool minePrev = _sb.IsLocalPeer(prevInputOwner);
            o.CachedInputOwner = o.IsInputOwner;
            if (!_predicting)
                return;
            if (mineNow && !o.CachedStateOwner)
                JoinResim(o);
            else if ((!mineNow || o.CachedStateOwner) && minePrev && !o.SpawnPredictionParticipant && !o.PredictedByAll)
                LeaveResim(o);
        }

        internal void OnStateOwnershipChanged(NetworkObject o)
        {
            RefreshPredictedByAll(o);
            if (o.CachedStateOwner)
            {
                LeaveResim(o);
                o.SpawnPredictionParticipant = false;
            }
            else if (_predicting && o.Alive && o.CachedInputOwner)
                JoinResim(o);
        }

        /// <summary>Dispatch-list membership by <see cref="NetworkObject.Runs"/>, the forward tick's also by state ownership. Lost interest or
        /// deactivation is NOT a despawn: a resimulated object keeps its membership.</summary>
        private void RefreshExecution(NetworkObject o)
        {
            o.Running = o.Runs;
            if (o.Running)
            {
                _exec.Add(o);
                if (o.CachedStateOwner)
                    _ownedExec.Add(o);
                else
                    _ownedExec.Remove(o);
                if (o.ResimIndex >= 0)
                    _resimExec.Add(o);
                QueueApply(o);
            }
            else
            {
                _exec.Remove(o);
                _ownedExec.Remove(o);
                _resimExec.Remove(o);
            }
        }

        internal void OnProxyDespawned(NetworkObject o)
        {
            LeaveResim(o);
            o.SpawnPredictionParticipant = o.PredictedByAll = false;
        }

        private void ClearResim()
        {
            for (int i = 0; i < _resimulated.Count; i++)
                (_resimulated[i].SpawnPredictionParticipant, _resimulated[i].PredictedByAll, _resimulated[i].ResimIndex) = (false, false, -1);
            _resimulated.Clear();
            _resimExec.Clear();
            _rolledBack.Clear();
            _written.Clear();
            _writtenTo = 0;
            _errReceived.Clear();
        }

        private void BeginPredictedSpawnResim()
        {
            for (int i = 0; i < _resimulated.Count; i++)
            {
                var o = _resimulated[i];
                if (!o.SpawnPredictionParticipant || !World.IsPredictedSpawn(o.Entity))
                    continue;
                o.Alive = false;
                _resimExec.Remove(o);
            }
        }

        private void EndPredictedSpawnResim()
        {
            for (int i = _resimulated.Count - 1; i >= 0; i--)
            {
                var o = _resimulated[i];
                if (!o.SpawnPredictionParticipant || !World.IsPredictedSpawn(o.Entity) || o.PredictionResimFrame == _frameId)
                    continue;
                // This resimulation did not create it again. Begin parked it inactive, which Despawn reads as gone.
                o.Alive = true;
                Despawn(o);
            }
        }

        private Tick _resimTarget    = Tick.Invalid;
        private Tick _reconciledAuth = Tick.Invalid;
        private bool _reconciled;
        private bool _skippedTicksRan;

        private bool PredictsPhysics => _sb.PhysicsPrediction && _sb.PhysicsType != PhysicsType.None;

        // Collect the ticks' writes for the next rollback. A tickless frame reconciles only if server state went live (an incomplete tick).
        private void EndPredictedTicks()
        {
            if (TicksThisFrame == 0)
            {
                if (World.ConnectionTick(_pacerConn) != _reconciledAuth)
                    Reconcile(ticksFollow: false);
                return;
            }

            CollectWrites();
            if (_reconciled || _ranOn)
            {
                // What it shows is a prediction: the next resimulation re-runs these ticks and measures what it showed.
                if (!_predictedThrough.IsValid || SteppedTick > _predictedThrough)
                    _predictedThrough = SteppedTick;
                _resimTarget = SteppedTick;
            }

            if (!_reconciled && _simulates)
                _applyAllPredicted = true;
        }

        internal Tick FollowTick(NetworkPlayerId stateOwner)
        {
            long conn = _predicting ? _pacerConn : _sb.SourceConnection(stateOwner.Native);
            return conn == NetickWorld.InvalidConnection ? Tick.Invalid : World.ConnectionTick(conn);
        }

        private Tick _resimAuth;
        private uint _frameId;

        /// <summary>An object a resimulation wrote, and the entity it was bound to then: a despawn or a reuse since
        /// leaves it.</summary>
        private readonly struct Written
        {
            public readonly NetickEntityId Entity;
            public readonly NetworkObject  Object;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Written(NetickEntityId entity, NetworkObject o) => (Entity, Object) = (entity, o);

            public bool Holds { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Object.Alive && Object.Entity == Entity; }
        }

        private List<Written> _rolledBack = new();
        private uint          _rolledBackFrame;

        internal bool RolledBackThisFrame { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _predicting && _rolledBackFrame == _frameId; }

        private List<Written> _written = new();
        private int           _writtenTo;

        // Roll back to server state and re-run the predicted ticks: at the first tick (ticksFollow), or when state went live without ticks.
        // Too far ahead of the server to re-run, it rolls back only onto new server state, and with none what it shows runs on.
        private void Reconcile(bool ticksFollow)
        {
            Tick target = default, auth = World.ConnectionTick(_pacerConn);
            bool fresh = auth.IsValid && auth != _reconciledAuth;
            _reconciledAuth = auth;
            bool locked = World.TryGetClock(out NetickClock ck) && auth.IsValid;
            if (locked)
                target = ck.TargetTick;
            // Resimulate once locked on a target with server state, while it fits the input ring, and simulates.
            _pastWindow = !locked || target - auth >= _maxPredictedTicks;
            _ranOn      = false;
            bool run = !_pastWindow && _simulates;
            if (!run && !fresh && _simulates)
            {
                RunOn(ticksFollow, auth);
                return;
            }

            // Revert last frame's writes; this frame's fill the set again (the core skips dead or acquired entries). What it drains changed
            // since drawn: the last ticks' writes, then those on objects this client owns.
            (_rolledBack, _written) = (_written, _rolledBack);
            _written.Clear();
            _rolledBackFrame = _frameId;
            Raise(BeforeRollback);
            for (int i = 0; i < _rolledBack.Count; i++)
                if (_rolledBack[i].Holds)
                {
                    NetworkObject o = _rolledBack[i].Object;
                    WakeSmooth(o);
                    if (!o.CachedStateOwner)
                        QueueApply(o);
                }

            while (World.NextLocalWrite(ref _writtenTo, out NetickEntityId changed))
                if (TryGetBound(changed, out NetworkObject owned))
                    WakeSmooth(owned);
            World.RevertLocalWrites();
            _writtenTo = 0;
            RestorePredictedParents();
            Raise(AfterRollback);
            // What arrived starts and is told on the server's state, then applied below with the rest.
            TellArrivals();
            // Invalid until a resimulation completes: a frame without one has nothing to measure, and a snap onto server state too far
            // behind to re-run from is no error to smooth.
            _resimTarget      = Tick.Invalid;
            _reconciled       = false;
            ResimulationCount = ResimulationStep = 0;
            if (run)
                BeginPredictedSpawnResim();
            if (_simulates)
            {
                // Onto server state: the ticks start there, not where the last ones left transforms and bodies.
                if (_sb.PhysicsType != PhysicsType.None)
                    _sb.LocalBodies.Settle();
                QueueDrawnPredicted();
                _sb.IsRollback = true;
                try
                {
                    using (Monitor.NetcodeIntoGameEngineProfiler.Auto())
                        ApplyQueued();
                }
                finally
                {
                    _sb.IsRollback = false;
                }
                _sb.SyncPhysicsTransforms();
            }

            // Received RPCs run on the server's state, before the resimulation.
            _sb.Rpc.DrainDeferred();
            if (!run)
                return;
            _reconciled = true;
            bool holds = PredictsPhysics, held = false;
            // Re-run [auth+1 .. end] off the input ring: predicted ticks, and ticks a clock jump skipped, which run every object. A clock
            // that stepped far back starts a new timeline.
            Tick end = ticksFollow ? target - 1 : target;
            if (_predictedThrough.IsValid && _predictedThrough - target > _maxPredictedTicks)
                _predictedThrough = Tick.Invalid;
            ResimulationCount = _predictedThrough.IsValid ? Math.Max(0, Math.Min(end, _predictedThrough) - auth) : 0;
            _inPredictedTicks = true;
            try
            {
                for (Tick t = auth + 1; t <= end; t++)
                {
                    CurrentSimTick   = t;
                    IsResimulating   = _predictedThrough.IsValid && t <= _predictedThrough;
                    ResimulationStep = IsResimulating ? t - (auth + 1) : 0;
                    FirstForwardTick = !IsResimulating && !_skippedTicksRan;
                    LastForwardTick  = !IsResimulating && !ticksFollow && t == end;
                    _skippedTicksRan |= !IsResimulating;
                    // A tick that already ran moves only the bodies this client predicts; a new one moves every body.
                    if (holds && IsResimulating != held)
                    {
                        if (IsResimulating)
                            _sb.LocalBodies.Freeze();
                        else
                            _sb.LocalBodies.Release();
                        held = IsResimulating;
                    }

                    using (IsResimulating ? Monitor.ResimulateProfiler.Auto() : Monitor.TickProfiler.Auto())
                        PredictTick();
                    // The tick last frame showed, re-predicted on newer authority: any difference is misprediction.
                    if (t == _errBaseTick)
                        MeasureErrors();
                }
            }
            finally
            {
                IsResimulating    = false;
                _inPredictedTicks = false;
                if (held)
                    _sb.LocalBodies.Release();
            }
            if (end > auth && (!_predictedThrough.IsValid || end > _predictedThrough))
                _predictedThrough = end;
            EndPredictedSpawnResim();
            if (!ticksFollow)
            {
                CollectWrites();
                _resimTarget = target;
            }

            _resimAuth = auth;
            FlushLocalDespawns();   // mispredicted spawns leave before they render
            Raise(AfterResimulation);
        }

        // Too far ahead of the server to re-run, with nothing new from it: nothing is taken back, and the ticks go on from what this
        // client shows. The server's next state corrects it as any misprediction.
        private void RunOn(bool ticksFollow, Tick auth)
        {
            for (int i = 0; i < _written.Count; i++)
                if (_written[i].Holds)
                    WakeSmooth(_written[i].Object);
            while (World.NextLocalWrite(ref _writtenTo, out NetickEntityId changed))
                if (TryGetBound(changed, out NetworkObject owned))
                    WakeSmooth(owned);
            // The ticks' scan finds again what differs from server state, which the rollback that state brings takes back.
            World.ClearLocalWrites();
            _written.Clear();
            _writtenTo = 0;
            TellArrivals();
            if (_toApply.Count > 0)
            {
                using (Monitor.NetcodeIntoGameEngineProfiler.Auto())
                    ApplyQueued();   // what arrived or joined, onto the engine before the ticks move it
                _sb.SyncPhysicsTransforms();
            }

            _resimTarget      = Tick.Invalid;
            _reconciled       = false;
            _ranOn            = true;
            _resimAuth        = auth;
            ResimulationCount = ResimulationStep = 0;
            _sb.Rpc.DrainDeferred();
            if (!ticksFollow)
                CollectWrites();
        }

        private bool _applyAllPredicted;

        private void QueueDrawnPredicted()
        {
            if (_applyAllPredicted)
            {
                _applyAllPredicted = false;
                for (int i = 0; i < _resimulated.Count; i++)
                    QueueApply(_resimulated[i]);
                return;
            }

            for (int i = 0; i < _active.Count; i++)
                if (_active[i].ResimIndex >= 0)
                    QueueApply(_active[i]);
        }

        // A tick inside the reconcile: a rerun runs what this client predicts, a skipped one every object, unstepped and unsent. Physics too.
        private void PredictTick()
        {
            using (IsResimulating ? default : Monitor.FixedUpdateProfiler.Auto())
            {
                Raise(BeforeFixedUpdate);
                if (IsResimulating)
                    _resimExec.FixedUpdate(TickSet.All, rerun: true);
                else
                    _exec.FixedUpdate(TickSet.All);
                Raise(AfterFixedUpdate);
                FirstForwardTick = LastForwardTick = false;
            }

            StartSpawned();
            if (!IsResimulating)
            {
                ApplyAttachment();
                _sb.SyncPhysicsTransforms();
            }

            using (IsResimulating ? default : Monitor.GameEngineIntoNetcodeProfiler.Auto())
            {
                if (!IsResimulating)
                    _ownedExec.Capture(ownedOnly: true);
                _resimExec.Capture(ownedOnly: false);
            }
        }

        // What the ticks wrote, after jobs join: shown at the frame's end, taken back by the next rollback.
        private void CollectWrites()
        {
            World.DetectLocalWrites();
            while (World.NextLocalWrite(ref _writtenTo, out NetickEntityId written))
                if (TryGetBound(written, out NetworkObject wo))
                {
                    _written.Add(new Written(written, wo));
                    QueueApply(wo);
                }
        }
    }
}
