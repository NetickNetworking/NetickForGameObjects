using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    /// <summary>A sandbox's tick and render loop: applying state, the frame order, and attached behaviours. Its other
    /// parts hold prediction (.CSP), input rings (.Input), objects (.Objects) and the render side (.Render).</summary>
    internal sealed partial class Simulation
    {
        private readonly NetworkSandbox _sb;
        internal NetickWorld   World   => _sb.World;
        private NetworkMonitor Monitor => _sb.Monitor;

        internal bool Playback;

        internal Tick CurrentSimTick { get; set; }

        internal Tick SteppedTick { get; private set; }

        internal bool FirstForwardTick, LastForwardTick;
        internal int  TicksThisFrame;

        private bool _syncDue;

        /// <summary>This frame runs the game's network callbacks; a client runs none until connected and in its server's loaded
        /// scene.</summary>
        private bool _simulates = true;

        internal bool InterpolateLocal = true;

        /// <summary>True only during NetworkRender, when [Smooth] getters report interpolated values. Per sandbox: several can share a process.</summary>
        internal bool IsRendering;

        private readonly ExecutionList _exec;
        private readonly ExecutionList _ownedExec;

        internal event Action BeforeFixedUpdate, AfterFixedUpdate, BeforeUpdate, AfterUpdate, BeforeRender, AfterRender;
        internal event Action BeforeRollback, AfterRollback, AfterResimulation;

        private void Raise(Action ev)
        {
            try
            {
                ev?.Invoke();
            }
            catch (Exception e)
            {
                _sb.LogException(e);
            }
        }

        internal Simulation(NetworkSandbox sandbox, IReadOnlyList<NetworkObject> prefabs, bool predict)
        {
            _sb             = sandbox;
            _exec           = new ExecutionList(sandbox, 0);
            _ownedExec      = new ExecutionList(sandbox, 1);
            _resimExec      = new ExecutionList(sandbox, 2);
            _predictEnabled = predict;
            // Prefab type ids follow registration order so server + client agree (same list, same order, both ends). Id 0 is reserved.
            if (prefabs != null)
                for (int i = 0; i < prefabs.Count; i++)
                    if (prefabs[i] != null)
                        AddPool(new NetworkObjectPool(prefabs[i], i + 1, null));
        }

        // One loop for authority and prediction: poll, drain, apply and send once per frame. Received state goes live at the first tick, where a
        // predicting client reconciles. Render follows, in this Update or the LateUpdate.
        internal void Simulate(float deltaTime)
        {
            if (Playback)
            {
                SimulatePlayback(deltaTime);
                return;
            }

            using (Monitor.UpdateEntryPoint.Auto())
            {
                PruneAttached();
                // Removals queued outside a tick reach the core before this frame's packets, which could otherwise confirm a cancelled prediction first.
                FlushLocalDespawns();
                // Before anything touches state: a predicted proxy's live still holds what was shown, the reconcile's error baseline.
                CaptureErrorBaseline();
                using (Monitor.ReceiveProfiler.Auto())
                    _sb.PollInbound();
                TakeReceived();
                _simulates = !_sb.IsClientNotReady;
                if (_simulates && _sb.IsPlayer && _sb.InputEnabled)
                    _sb.Events.Input();
                if (_simulates && _sb.IsPlayer && _sb.LagCompensation)
                    StageRewindContext();
                if (_simulates && _sb.InvokeUpdate)
                    using (Monitor.UpdateProfiler.Auto())
                    {
                        Raise(BeforeUpdate);
                        _exec.Update();
                        Raise(AfterUpdate);
                    }

                World.ClockAdvance(_predicting ? _pacerConn : NetickWorld.InvalidConnection, deltaTime);
                TicksThisFrame = 0;
                while (World.ClockStep())
                {
                    TicksThisFrame++;
                    World.TryGetClock(out NetickClock ck);
                    // predicting: chase the clock's lead target. authoritative: the post-step tick we AUTHOR.
                    Tick tick = _predicting ? ck.TargetTick : World.Tick + 1;
                    bool last = ck.IsLastStep;
                    _syncDue |= !_sb.DividesSync || tick % _sb.SyncDivisor == 0;
                    bool build = last && _syncDue;
                    if (ck.IsFirstStep)
                        BeginTicks();
                    // LOCAL interpolation's From = state BEFORE the frame's last tick, so it is captured here, ahead of that tick's FixedUpdate.
                    if (last && InterpolateLocal)
                        World.CaptureLocalFrom();
                    // One SendOutbound drains exactly one build, else reliable fragments strand.
                    using (Monitor.TickProfiler.Auto())
                        StepTick(tick, first: ck.IsFirstStep, last: last, buildPackets: build);
                    _syncDue &= !build;
                }

                if (TicksThisFrame > 0)
                    ClearStagedInput();                     // the ticks took it; a frame with none keeps adding to it
                if (_predicting)
                    EndPredictedTicks();
                if (_claims.Count > 0)
                    HandOverClaims();
                ApplyAttachment();
                ApplyParents();                             // the hierarchy first, so a local pose lands under its parent
                using (Monitor.NetcodeIntoGameEngineProfiler.Auto())
                    Apply();
                using (Monitor.SendProfiler.Auto())
                    _sb.SendOutbound();
            }
        }

        private void TakeReceived()
        {
            _sb.TellConnectedToServer();                // a client, once its server's state arrived, before its objects start
            _sb.TellLeaves();                           // a departing player's objects are still there
            DrainEvents();
            if (!_predicting)
            {
                TellArrivals();                         // they start, then the joins, each with its player's objects
                _sb.Rpc.DrainDeferred();                // RPCs that arrived with their object's birth
            }                                           // a predicting client does both after its rollback

            DrainRecvChanges();
            ApplyOwned();                               // what this peer just took over, before its ticks capture it
        }

        // The frame's first tick, with what arrived now live: a predicting client rolls back to it and re-runs its predicted ticks first.
        private void BeginTicks()
        {
            TakeReceived();
            _simulates = !_sb.IsClientNotReady;
            if (_predicting)
                Reconcile(ticksFollow: true);
        }

        private void SimulatePlayback(float deltaTime)
        {
            using (Monitor.UpdateEntryPoint.Auto())
            {
                FlushLocalDespawns();
                if (!_sb.Replay.Advance(deltaTime))
                {
                    _sb.Shutdown();                         // deferred to the end of this frame
                    return;
                }

                _sb.TellLeaves();
                DrainEvents();
                _sb.TellJoins();
                _sb.Rpc.DrainDeferred();
                DrainRecvChanges();
                ApplyAttachment();
                ApplyParents();
                using (Monitor.NetcodeIntoGameEngineProfiler.Auto())
                    Apply();
                _sb.Replay.RaiseSeeked();
            }
        }

        internal void Render(float deltaTime)
        {
            // A replay sandbox draws its clip, which Simulate advances: it skips the live render clock, parent following and the render hooks.
            bool draw = _sb.InvokesRender;
            using (Monitor.RenderEntryPoint.Auto())
            {
                if (!Playback)
                {
                    World.RenderAdvance(deltaTime);
                    FollowDrawnParents();
                }

                if (draw)
                    BeginSmoothing(deltaTime);              // AFTER RenderAdvance: draws bracket off that play head
                try
                {
                    using (Monitor.OnChangedProfiler.Auto())
                        RunOnChanged();
                    // [Smooth] properties report INTERPOLATED values while set: exactly NetworkRender, not the OnChanged pass, which uses records.
                    if (draw)
                    {
                        IsRendering = true;
                        if (_simulates)
                            using (Monitor.RenderProfiler.Auto())
                            {
                                if (!Playback)
                                    Raise(BeforeRender);
                                _exec.Render();
                                if (!Playback)
                                    Raise(AfterRender);
                            }

                        if (!Playback && _sb.LocalBodies.HasAny)
                            _sb.LocalBodies.Draw(World.TryGetClock(out NetickClock clock) ? clock.Alpha : 1f);
                    }
                }
                finally
                {
                    IsRendering = false;                    // a throwing callback must not strand the flag
                }
            }
        }

        // The forward tick: stamp it, write staged input, run the game logic, flush RPCs, Step. Authoritative peers run what they own and attached
        // behaviours; a predicting client runs every object. Datagrams serialize only on the frame's last tick (buildPackets).
        private void StepTick(Tick simTick, bool first, bool last, bool buildPackets)
        {
            CurrentSimTick = SteppedTick = simTick;
            WriteStagedInput(simTick);
            _inPredictedTicks = _predicting;
            if (_simulates)
                using (Monitor.FixedUpdateProfiler.Auto())
                {
                    FirstForwardTick = first && !_skippedTicksRan;
                    LastForwardTick  = last;
                    Raise(BeforeFixedUpdate);
                    if (_predicting)
                        _exec.FixedUpdate(TickSet.All);
                    else
                        _ownedExec.FixedUpdate(TickSet.Owned);
                    Raise(AfterFixedUpdate);
                    FirstForwardTick = LastForwardTick = false;
                }

            StartSpawned();
            ApplyAttachment();
            _sb.SyncPhysicsTransforms();                // colliders where the tick left their transforms, for the next tick's queries
            _sb.TellOwnJoin();
            using (Monitor.GameEngineIntoNetcodeProfiler.Auto())
            {
                _ownedExec.Capture(ownedOnly: true);
                if (_predicting)
                    _resimExec.Capture(ownedOnly: false);
            }

            FlushLocalDespawns();
            StartSpawned();                             // what its NetworkDestroy spawned, before the tick is sent
            _inPredictedTicks = false;
            _sb.InterestManagement.Tick();              // cells of moved objects and areas, before the tick is sent
            _sb.Rpc.Flush();                            // queued RPCs -> core messages (before Step packetizes)
            using (Monitor.ProcessStateChangesProfiler.Auto())
                World.Step(buildPackets);
            _sb.Recorder.OnTick();
        }

        // NetcodeIntoGameEngine runs where not this peer's ticks changed state: receive, rollback, resimulation. Binding, regained interest,
        // reparenting and owner changes apply once.

        private readonly List<NetworkObject> _toApply = new();

        internal void QueueApply(NetworkObject o)
        {
            if (o.ApplyQueued || o.Appliers.Length == 0)
                return;
            o.ApplyQueued = true;
            _toApply.Add(o);
        }

        private void ApplyOwned()
        {
            for (int i = 0; i < _toApply.Count; i++)
                if (_toApply[i].CachedStateOwner)
                    Apply(_toApply[i]);
        }

        /// <summary>A new host's objects show what it took over, its last snapshot's state included, before the game is told it is host.</summary>
        internal void ApplyTakenOver()
        {
            DrainRecvChanges();
            _takingOver = false;
            ApplyOwned();
        }

        private void Apply()
        {
            for (int i = 0; i < _parentTrailing.Count; i++)
                if (_parentTrailing[i].Object is not null)
                    QueueApply(_parentTrailing[i].Object);
            ApplyQueued();
        }

        private void ApplyQueued()
        {
            int count = _toApply.Count;                      // what these queue waits for the next frame
            for (int i = 0; i < count; i++)
                if (_toApply[i].NestedRoot is null)          // an object carries those nested in it: it goes first
                    Apply(_toApply[i]);
            for (int i = 0; i < count; i++)
                Apply(_toApply[i]);
            _toApply.RemoveRange(0, count);
        }

        private void Apply(NetworkObject o)
        {
            if (!o.ApplyQueued)
                return;
            o.ApplyQueued = false;
            if (!o.Alive || !o.Running)
                return;
            NetworkBehaviour[] behaviours = o.Appliers;
            for (int i = 0; i < behaviours.Length; i++)
                try
                {
                    behaviours[i].NetcodeIntoGameEngine();
                }
                catch (Exception e)
                {
                    NetworkSandbox.LogBehaviourException(e, behaviours[i]);
                }

            ApplyNested(o);
        }

        private void ApplyNested(NetworkObject root)
        {
            for (int i = 0; root.Nested != null && i < root.Nested.Length; i++)
            {
                NetworkObject nested = root.Nested[i];
                if (nested.Appliers.Length == 0)
                    continue;
                nested.ApplyQueued = true;
                Apply(nested);
            }
        }

        // Stateless game logic on the network's ticks, in the objects' execution lists. Attach and detach apply at the tick's end, in order,
        // as a spawn starts; outside a tick, at the next one's end.

        private readonly List<NetickBehaviour>                              _attached   = new();
        private readonly List<(NetickBehaviour b, bool attach, bool resim)> _attachment = new();

        internal void Attach(NetickBehaviour b, bool resimulate)
        {
            if (b == null || b is NetworkBehaviour)
                return;
            if (b.Attached && !ReferenceEquals(b.Sandbox, _sb))
                _sb.LogError($"'{b.name}' already runs in sandbox '{b.Sandbox.name}'; detach it there first.", b);
            else
                _attachment.Add((b, true, resimulate));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Detach(NetickBehaviour b)
        {
            if (b is not null)
                _attachment.Add((b, false, false));
        }

        /// <summary>The attaches and detaches asked for since the last call, in order. A behaviour detached before it started still starts first.</summary>
        internal void ApplyAttachment()
        {
            for (int i = 0; i < _attachment.Count; i++)
            {
                var (b, attach, resim) = _attachment[i];
                if (b == null)
                    continue;
                if (attach)
                    AttachNow(b, resim);
                else
                    DetachNow(b);
            }

            _attachment.Clear();
        }

        internal void AttachNow(NetickBehaviour b, bool resimulate)
        {
            if (b.Attached)
            {
                if (!ReferenceEquals(b.Sandbox, _sb))
                    _sb.LogError($"'{b.name}' already runs in sandbox '{b.Sandbox.name}'; detach it there first.", b);
                return;
            }

            (b.Sandbox, b.Object, b.Resimulates, b.AttachedIndex) = (_sb, null, resimulate, _attached.Count);
            _attached.Add(b);
            _exec.Add(b);
            _ownedExec.Add(b);
            if (_predicting)
                _resimExec.Add(b);
            Call(b, start: true);
        }

        private void DetachNow(NetickBehaviour b)
        {
            if (!b.Attached || !ReferenceEquals(b.Sandbox, _sb))
                return;
            Forget(b);
            int at = b.AttachedIndex;
            if (at < _attached.Count && ReferenceEquals(_attached[at], b))
                RemoveAttached(at);
            b.AttachedIndex = -1;
            Call(b, start: false);
        }

        private void Call(NetickBehaviour b, bool start)
        {
            try
            {
                if (start)
                    b.NetworkStart();
                else
                    b.NetworkDestroy();
            }
            catch (Exception e)
            {
                _sb.LogException(e, b);
            }
        }

        private void Forget(NetickBehaviour b)
        {
            _exec.Remove(b);
            _ownedExec.Remove(b);
            _resimExec.Remove(b);
        }

        private void RemoveAttached(int at)
        {
            NetickBehaviour gone = _attached[at];
            _attached.SwapRemoveAt(at).AttachedIndex = at;
            gone.AttachedIndex                       = -1;
        }

        private void PruneAttached()
        {
            for (int i = _attached.Count - 1; i >= 0; i--)
                if (_attached[i] == null)
                {
                    Forget(_attached[i]);
                    RemoveAttached(i);
                }
        }

        internal void GetAttached(List<NetickBehaviour> into)
        {
            into.AddRange(_attached);
            foreach (var (b, attach, resim) in _attachment)
                if (!attach)
                    into.Remove(b);
                else if (!into.Contains(b))
                {
                    if (!b.Attached)
                        b.Resimulates = resim;
                    into.Add(b);
                }
        }

        internal void TakeOver(Simulation old)
        {
            InterpolateLocal = old.InterpolateLocal;
            foreach (NetworkObjectPool pool in old._pools.Values)
                AddPool(pool);
            (OnPredictedSpawnConfirmed, OnPredictedSpawnRejected)            = (old.OnPredictedSpawnConfirmed, old.OnPredictedSpawnRejected);
            (BeforeFixedUpdate, AfterFixedUpdate, BeforeUpdate, AfterUpdate) = (old.BeforeFixedUpdate, old.AfterFixedUpdate, old.BeforeUpdate, old.AfterUpdate);
            (BeforeRender, AfterRender, BeforeRollback, AfterRollback)       = (old.BeforeRender, old.AfterRender, old.BeforeRollback, old.AfterRollback);
            AfterResimulation                                                = old.AfterResimulation;
        }

        private void TeardownScripts(bool destroyCallbacks)
        {
            for (int i = _attached.Count - 1; i >= 0; i--)
            {
                NetickBehaviour b = _attached[i];
                b.AttachedIndex = -1;
                if (b != null && destroyCallbacks)
                    Call(b, start: false);
            }

            _attached.Clear();
            _attachment.Clear();
        }
    }
}
