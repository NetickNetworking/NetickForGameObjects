using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    // The render side: change callbacks, prediction-error measurement and render interpolation.
    internal sealed partial class Simulation
    {
        // Render-phase callbacks from the receive and local-write sets. Received changes wait for playback, local ones fire at once; shadows dedupe.

        private struct PendingChange
        {
            public uint Generation;
            public Tick DataTick;
            public Tick DueTick;     // earliest received tick not yet shown to remote callbacks
            public bool LocalDirty;  // new state arrived that live/local callbacks have not yet seen
        }

        private readonly Dictionary<uint, PendingChange>    _pendingChanges = new();
        private readonly List<NetworkObject>                _unprimed       = new();
        private readonly List<(uint key, PendingChange ch)> _pendingSnap    = new();

        private void ParkChange(NetickEntityId e)
        {
            Tick got = World.RecvTick(e);
            Tick due = _pendingChanges.TryGetValue(e.Index, out PendingChange waiting) &&
                       waiting.Generation == e.Generation && waiting.DueTick.IsValid && (!got.IsValid || waiting.DueTick <= got)
                ? waiting.DueTick : got;
            _pendingChanges[e.Index] = new PendingChange { Generation = e.Generation, DataTick = got, DueTick = due, LocalDirty = true };
        }

        /// <summary>Visit a new object in its first frame, against its inspector values. <paramref name="catchingUp"/>: not ours.</summary>
        private void AwaitFirstVisit(NetworkObject o, bool catchingUp)
        {
            if (!o.HasOnChanged)
                return;
            o.CatchingUp = catchingUp;
            _unprimed.Add(o);
        }

        private void FirstVisits()
        {
            for (int i = _unprimed.Count - 1; i >= 0; i--)
            {
                var o = _unprimed[i];
                if (o.Alive && !o.PrimedOnChanged)
                    if (Playback)
                        VisitReplay(o);
                    else
                        Visit(o);
                if (o.PrimedOnChanged || !o.Alive)
                    _unprimed.RemoveAt(i);
            }
        }

        private void CatchUpOnInterest(NetworkObject o)
        {
            if (!o.HasOnChanged || !o.PrimedOnChanged)
                return;
            o.CatchingUp = true;
            ParkChange(o.Entity);
        }

        private bool _takingOver;

        /// <summary>A migration: an object whose state now comes from another member catches up on the first state it receives, a host-client
        /// one's every proxy, a mesh one's from <paramref name="lostHost"/>, as the game last saw it or as it is now: the successor's takeover
        /// may arrive before the room names it here. A successor also catches up on what it recovers and refills.</summary>
        internal void CatchUpAfterMigration(uint lostHost, bool moved, bool takingOver)
        {
            for (int i = 0; i < _objects.Length; i++)
                if (_objects[i] is { HasOnChanged: true, CachedStateOwner: false } o && (moved || o.StateOwner.Native == lostHost || o.ShownStateOwner.Native == lostHost))
                    o.CatchUpOnReceive = true;
            _takingOver |= takingOver;
        }

        /// <summary>Park entities with new state, after DrainEvents so this frame's proxies exist; the newest tick wins, one visit each.</summary>
        private void DrainRecvChanges()
        {
            while (World.PollRecvEntity(out NetickEntityId e))
            {
                if (!TryGetBound(e, out var o))
                    continue;
                // The receive set also wakes interpolation and parents, and is drained ONCE: every consumer is served here, before the filter.
                WakeSmooth(o);
                QueueParentChecks(o);
                QueueApply(o);
                if (o.ResimIndex >= 0 && o.HasSmooth)
                    _errReceived.Add(o);   // what it showed is its previous state, which the error is measured from
                if (!o.HasOnChanged)
                    continue;
                if (o.CatchUpOnReceive || (_takingOver && o.CachedStateOwner))
                    (o.CatchUpOnReceive, o.CatchingUp) = (false, true);
                ParkChange(e);
            }
        }

        /// <summary>Fire the due callbacks. Must run AFTER World.RenderAdvance — the gate reads the play head that call moves.</summary>
        private void RunOnChanged()
        {
            // Live readers fire now for local writes and what the rollback took back unrewritten; the rest wait for playback.
            int cursor = 0;
            while (World.NextLocalWrite(ref cursor, out NetickEntityId le))
                if (TryGetBound(le, out var lo) && lo.HasOnChanged && lo.WatchesLive)
                    Visit(lo);
            if (RolledBackThisFrame)
                for (int i = 0; i < _rolledBack.Count; i++)
                    if (_rolledBack[i].Holds && _rolledBack[i].Object.HasOnChanged && _rolledBack[i].Object.WatchesLive)
                        Visit(_rolledBack[i].Object);
            // Predicting reconciliation consumes this set; authoritative modes must clear it here so it remains a per-frame set.
            if (!_predicting)
                World.ClearLocalWrites();
            if (_unprimed.Count > 0)
                FirstVisits();
            if (_pendingChanges.Count == 0)
                return;
            _pendingSnap.Clear();
            foreach (var kv in _pendingChanges)
                _pendingSnap.Add((kv.Key, kv.Value));
            for (int i = 0; i < _pendingSnap.Count; i++)
            {
                var (key, pending) = _pendingSnap[i];
                if (!_pendingChanges.TryGetValue(key, out PendingChange current) || current.Generation != pending.Generation || current.DataTick != pending.DataTick)
                    continue;
                if (ObjectAt(key) is { } o && o.Entity.Generation == pending.Generation)
                {
                    if (Playback)
                        VisitReplay(o);
                    else if (!o.NeedsRemoteOnChanged)
                        Visit(o);
                    else
                    {
                        // To is the record AFTER the play head, hence the +1.
                        Tick rt = World.RenderTick(o.Entity);
                        if (rt.IsValid && pending.DueTick.IsValid && rt + 1 < pending.DueTick)
                        {
                            if (pending.LocalDirty && o.WatchesLive)
                            {
                                bool keepCatchingUp = o.CatchingUp;
                                Visit(o);
                                o.CatchingUp = keepCatchingUp;
                                if (_pendingChanges.TryGetValue(key, out current) && current.Generation == pending.Generation && current.DataTick == pending.DataTick)
                                {
                                    current.LocalDirty   = false;
                                    _pendingChanges[key] = current;
                                }
                            }

                            continue;
                        }

                        Visit(o);
                        if (rt.IsValid && pending.DataTick.IsValid && rt + 1 < pending.DataTick)
                        {
                            // More was received past the moment shown: visit again when the play head reaches the next tick.
                            if (_pendingChanges.TryGetValue(key, out current) && current.Generation == pending.Generation && current.DataTick == pending.DataTick)
                                _pendingChanges[key] = new PendingChange { Generation = pending.Generation, DataTick = pending.DataTick, DueTick = rt + 2 };
                            continue;
                        }
                    }
                }

                if (_pendingChanges.TryGetValue(key, out current) && current.Generation == pending.Generation && current.DataTick == pending.DataTick)
                    _pendingChanges.Remove(key);
            }

            _pendingSnap.Clear();
        }

        private unsafe void Visit(NetworkObject o)
        {
            int* live = o.CachedStatePtr;
            if (live == null || o.Shadow == null || o.Shadow.Length == 0)
                return;
            // An OWNED entity has no remote timeline: live IS the value. Otherwise resolve To once, holding the latest remote snapshot when drained.
            int* to = live;
            if (!o.CachedStateOwner && o.NeedsRemoteOnChanged)
            {
                if (World.TryInterpolate(o.Entity, out NetickInterp it, NetickInterpSource.Remote) && it.To != IntPtr.Zero)
                    to = (int*)it.To;
                else if (o.UsesLocalTimeline && TryLatestRemote(o, out int* latest))
                    to = latest;
            }

            VisitFrom(o, o.UsesLocalTimeline ? live : to, to, live, o.CatchingUp);
        }

        private unsafe void VisitReplay(NetworkObject o)
        {
            int* state = o.CachedStatePtr;
            if (state != null)
                VisitFrom(o, state, state, state, o.CatchingUp || _sb.Replay.Seeked);
        }

        private unsafe void VisitFrom(NetworkObject o, int* auto, int* remote, int* local, bool catchingUp)
        {
            // A proxy's NetworkStart waits for the rest of its batch; its first callbacks follow it.
            if (o.Shadow == null || o.Shadow.Length == 0 || o.StartPending)
                return;
            int** src = stackalloc int*[3];
            src[(int)OnChangedSource.Auto]   = auto;
            src[(int)OnChangedSource.Remote] = remote;
            src[(int)OnChangedSource.Local]  = local;
            if (!o.PrimedOnChanged)
                o.LoadDefaultShadow();
            var behs = o.NetworkedBehaviours;
            fixed (int* shadow = o.Shadow)
                for (int i = 0; i < behs.Length; i++)
                {
                    var table = behs[i].OnChangedTable;
                    if (table == null)
                        continue;
                    for (int k = 0; k < table.Length; k++)
                    {
                        var  e   = table[k];
                        int  off = behs[i].ObjectWord(e.LocalWord, e.Relevancy);
                        int* cur = src[(int)e.Source] + off;
                        int* pre = shadow + off;
                        if (!MemoryAllocation.Differs(cur, pre, e.Words))
                            continue;
                        Raise(behs[i], e, pre, cur, catchingUp);
                        for (int w = 0; w < e.Words; w++)
                            pre[w] = cur[w];
                    }
                }

            o.PrimedOnChanged = true;
            o.CatchingUp      = false;
        }

        private static unsafe void Raise(NetworkBehaviour b, in OnChangedEntry e, int* prev, int* cur, bool catchingUp)
        {
            try
            {
                e.Invoke(b, prev, cur, catchingUp);
            }
            catch (Exception ex)
            {
                NetworkSandbox.LogBehaviourException(ex, b);
            }
        }

        private void TeardownOnChanged()
        {
            _pendingChanges.Clear();
            _unprimed.Clear();
        }

        // What a predicting client showed against its new prediction, which its draws glide away.
        private Tick                         _errBaseTick = Tick.Invalid;
        private Tick                         _errAuthTick;
        private readonly List<NetworkObject> _errReceived = new();

        /// <summary>First in the frame, before PollInbound: copy the predictions the last ticks drew, which nothing else keeps.</summary>
        internal void CaptureErrorBaseline()
        {
            _frameId++;
            _skippedTicksRan = false;
            _errBaseTick     = Tick.Invalid;
            _errReceived.Clear();
            if (!_predicting || !_resimTarget.IsValid)
                return;
            (_errBaseTick, _errAuthTick) = (_resimTarget, _resimAuth);
            for (int i = 0; i < _written.Count; i++)
                if (_written[i].Holds)
                    CaptureError(_written[i].Object);
        }

        private unsafe void CaptureError(NetworkObject o)
        {
            if (!o.Alive || o.RenderBlock == null)
                return;
            int* live = o.CachedStatePtr;
            if (live == null)
                return;
            WalkErrorProperties(o, live, null, capture: true);
            o.ErrorBaselineFrame = _frameId;
        }

        // At last frame's tick, what each object showed against its new prediction. Only changed ones can differ: rolled back, received,
        // or changed by this resimulation (a knocked crate), which a scan finds.
        private void MeasureErrors()
        {
            for (int i = 0; i < _rolledBack.Count; i++)
                if (_rolledBack[i].Holds)
                    MeasureError(_rolledBack[i].Object);
            for (int i = 0; i < _errReceived.Count; i++)
                MeasureError(_errReceived[i]);
            World.DetectLocalWrites();
            while (World.NextLocalWrite(ref _writtenTo, out NetickEntityId written))
                if (TryGetBound(written, out NetworkObject o))
                {
                    _written.Add(new Written(written, o));
                    MeasureError(o);
                    QueueApply(o);
                }
        }

        // Shown: this frame's baseline, or the server's state at last frame's tick. Draws glide local-timeline ones only.
        private unsafe void MeasureError(NetworkObject o)
        {
            if (!o.Alive || o.RenderBlock == null || o.ErrorMeasuredFrame == _frameId)
                return;
            o.ErrorMeasuredFrame = _frameId;
            int* live = o.CachedStatePtr;
            if (live == null)
                return;
            int* shown = null;
            if (o.ErrorBaselineFrame != _frameId)
            {
                if (!World.TrySample(o.Entity, _errAuthTick, out NetickInterp then, NetickInterpSource.Remote) || then.From == IntPtr.Zero || then.FromTick > _errAuthTick)
                    return;
                shown = (int*)then.From;
            }

            CatchUpError(o);
            WalkErrorProperties(o, live, shown, capture: false);
            WakeSmooth(o);
        }

        // An object not drawn last frame first decays its error to that frame, so what is added now glides from its own start.
        private unsafe void CatchUpError(NetworkObject o)
        {
            if (!o.HasRenderError)
            {
                o.DrawnTime = _drawTime;
                return;
            }

            float dt = (float)(_drawTime - o.DrawnTime);
            if (dt <= 0f)
                return;
            o.DrawnTime = _drawTime;
            var behs = o.NetworkedBehaviours;
            fixed (float* block = o.RenderBlock)
                for (int i = 0; i < behs.Length; i++)
                {
                    var table = behs[i].SmoothTable;
                    if (table == null)
                        continue;
                    float* err = block + o.RenderFloats + behs[i].RenderOffsetFloats;
                    for (int k = 0; k < table.Length; k++)
                        if (table[k].Correct)
                        {
                            CorrectionOf(table[k], behs[i].Smoothing, out float decay, out float teleport);
                            SmoothMath.Decay(table[k].Kind, err + table[k].RenderFloat, decay, teleport, dt);
                        }
                }
        }

        // Capture copies live into the baseline; measuring adds shown minus live to the error. Across a teleport or parent change a
        // behaviour snaps: the two poses share no space to glide in.
        private unsafe void WalkErrorProperties(NetworkObject o, int* live, int* shown, bool capture)
        {
            float* current = stackalloc float[4];
            float* then    = stackalloc float[4];
            var    behs    = o.NetworkedBehaviours;
            fixed (float* block = o.RenderBlock)
                for (int i = 0; i < behs.Length; i++)
                {
                    var table = behs[i].SmoothTable;
                    if (table == null || !behs[i].CorrectsErrors(true))
                        continue;
                    float* errors    = block + o.RenderFloats + behs[i].RenderOffsetFloats;
                    float* baselines = errors + o.RenderFloats;
                    int    tword     = behs[i].TeleportWord;
                    if (tword >= 0)
                    {
                        int w     = behs[i].ObjectWord(tword, Relevancy.Everyone);
                        int jumps = live[w];
                        if (capture)
                            behs[i].ErrorBaselineJumps = jumps;
                        else if (jumps != (shown != null ? shown[w] : behs[i].ErrorBaselineJumps))
                        {
                            behs[i].ClearRenderError();
                            continue;
                        }
                    }

                    for (int k = 0; k < table.Length; k++)
                    {
                        var e = table[k];
                        if (!e.Correct || o.TimelineFor(behs[i].SourceOf(e)) != NetickInterpSource.Local)
                            continue;
                        int    n        = InterpKindInfo.Words(e.Kind);
                        int    w        = behs[i].ObjectWord(e.LocalWord, e.Relevancy);
                        float* baseline = baselines + e.RenderFloat;
                        if (capture)
                        {
                            SmoothMath.Dequantize(e.Kind, live + w, e.Q, baseline, n);
                            continue;
                        }

                        if (shown != null)
                        {
                            SmoothMath.Dequantize(e.Kind, shown + w, e.Q, then, n);
                            baseline = then;
                        }

                        SmoothMath.Dequantize(e.Kind, live + w, e.Q, current, n);
                        SmoothMath.AccumulateError(e.Kind, baseline, current, errors + e.RenderFloat);
                        if (AnyNonZero(errors + e.RenderFloat, n))
                            o.HasRenderError = true;
                    }
                }
        }

        // Drawn when read: the first read of an object's [Smooth] property in a frame interpolates all of its properties. The poll sets
        // wake an object; one with still brackets and no error rests, keeping what it drew.

        private const float DefaultCorrectionRate   = 10f;   // 1/s: ~100ms to converge
        private const float DefaultTeleportDistance = 2f;    // metres of error that reads as a teleport
        private const float DefaultTeleportAngle    = 1f;    // radians (~57 deg), the rotation equivalent

        private readonly List<NetworkObject> _active = new();
        private readonly List<HandoverSeed>  _seeds  = new();
        private readonly List<NetworkObject> _claims = new();
        private double                       _drawTime;

        private const double HandoverWait = 1.0;   // seconds a former state owner holds what it drew at most

        private unsafe struct HandoverSeed
        {
            public float*      Drawn, Out, Error;
            public InterpKind  Kind;
            public float       Threshold;
            public bool        Supplied;   // Base holds where the glide ends, not Out
            public fixed float Base[4];
        }

        private void AddSmooth(NetworkObject o)
        {
            if (!o.HasSmooth || o.RenderBlock != null)
                return;
            o.AllocRender();
            o.DrawnTime = _drawTime;
            WakeSmooth(o);
        }

        internal void HandOver(NetworkObject o, bool wasStateOwner)
        {
            if (o.RenderBlock == null)
                return;
            var behs = o.NetworkedBehaviours;
            for (int i = 0; i < behs.Length; i++)
                if (behs[i].SmoothTable != null)
                    behs[i].RecordDrawn(wasStateOwner);
            o.Handover      = Handover.Seed;
            o.HandoverSince = _drawTime;
            WakeSmooth(o);
        }

        internal void AwaitClaim(NetworkObject o)
        {
            o.ClaimAsked = World.Tick;
            if (o.AwaitsClaim)
                return;
            o.AwaitsClaim = true;
            _claims.Add(o);
        }

        // A claim's ownership event drains the frame after its tick, which ran the new state owner's scripts without taking the engine into
        // state: take it here, and glide from what was drawn.
        private void HandOverClaims()
        {
            for (int i = _claims.Count - 1; i >= 0; i--)
            {
                NetworkObject o    = _claims[i];
                bool          open = o.AwaitsClaim && o.Alive && !o.CachedStateOwner && World.Tick - o.ClaimAsked <= _sb.CoreConfig.StateOwnershipRequestTicks;
                if (open && !o.IsStateOwner)
                    continue;
                o.AwaitsClaim = false;
                _claims.SwapRemoveAt(i);
                if (open)
                {
                    o.InvokeCapture();
                    HandOver(o, wasStateOwner: false);
                }
            }
        }

        private void RemoveSmooth(NetworkObject o)
        {
            SleepSmooth(o);
            o.NeedsDraw = false;
            o.FreeRender();
        }

        /// <summary>Have its next read draw it; idempotent. Over-waking costs a draw, under-waking freezes it on screen.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WakeSmooth(NetworkObject o)
        {
            if (o.RenderBlock != null)
                o.NeedsDraw = true;
        }

        private void SleepSmooth(NetworkObject o)
        {
            int i = o.ActiveIndex;
            if (i < 0)
                return;
            _active.SwapRemoveAt(i).ActiveIndex = i;
            o.ActiveIndex                       = -1;
        }

        // Local writes wake local-timeline interpolation. This cursor does not consume the set, leaving it available to OnChanged.
        private void WakeFromLocalWrites()
        {
            int cursor = 0;
            while (World.NextLocalWrite(ref cursor, out NetickEntityId e))
                if (TryGetBound(e, out var o))
                    WakeSmooth(o);
        }

        /// <summary>A render frame begins, AFTER World.RenderAdvance moves the play head: local writes wake, and what still moves draws again.</summary>
        private void BeginSmoothing(float deltaTime)
        {
            _drawTime += deltaTime;
            WakeFromLocalWrites();
            for (int i = 0; i < _active.Count; i++)
                _active[i].NeedsDraw = true;
        }

        internal unsafe void Draw(NetworkObject o)
        {
            o.NeedsDraw = false;
            float dt = (float)(_drawTime - o.DrawnTime);
            o.DrawnTime = _drawTime;
            int* live = o.Alive && o.RenderBlock != null ? o.CachedStatePtr : null;
            bool moving;
            fixed (float* block = o.RenderBlock)
                moving = live != null && DrawProperties(o, block, live, dt);
            if (live != null)
                o.DrawVersion++;
            if (!moving)
                SleepSmooth(o);
            else if (o.ActiveIndex < 0)
            {
                o.ActiveIndex = _active.Count;
                _active.Add(o);
            }
        }

        private unsafe bool DrawProperties(NetworkObject o, float* block, int* live, float dt)
        {
            int**  from = stackalloc int*[3];
            int**  to   = stackalloc int*[3];
            float* al   = stackalloc float[3];
            bool*  got  = stackalloc bool[3];
            for (int s = 0; s < 3; s++)
                got[s] = false;
            // A standing error keeps the object active: it decays a little every frame, and zero is also the quaternion identity.
            bool remote     = false;
            bool hadError   = o.HasRenderError;
            bool anyError   = false;
            bool stayActive = false;
            var  behs       = o.NetworkedBehaviours;
            // After an ownership change, glide from what was drawn; a former state owner holds it until the new one's states reach its play head.
            bool seed     = o.Handover != Handover.None && !Playback;
            bool awaiting = false;
            int  seeds    = _seeds.Count;   // this draw's glides start here: a read inside it may draw another object
            try
            {
                for (int i = 0; i < behs.Length; i++)
                {
                    var table = behs[i].SmoothTable;
                    if (table == null)
                        continue;
                    float* res   = block + behs[i].RenderOffsetFloats;
                    int    slice = behs[i].StateOffsetWords;
                    int    tword = behs[i].TeleportWord;
                    float* err   = res + o.RenderFloats;
                    // An entry stepping its snap distance between records is an unsignalled teleport: the behaviour snaps.
                    SmoothSettings set     = behs[i].Smoothing;
                    bool           stepped = false;
                    for (int k = 0; k < table.Length && set.SnapDistance > 0f; k++)
                        if (table[k].Snaps)
                        {
                            int s = Timeline(o, behs[i].SourceOf(table[k]), live, from, to, al, got, ref remote);
                            int w = behs[i].ObjectWord(table[k].LocalWord, table[k].Relevancy);
                            stepped = SmoothSettings.Stepped(from[s] + w, to[s] + w, table[k].Q, set.SnapDistance);
                            break;
                        }

                    for (int k = 0; k < table.Length; k++)
                    {
                        var                 e     = table[k];
                        InterpolationSource src   = behs[i].SourceOf(e);
                        int                 s     = Timeline(o, src, live, from, to, al, got, ref remote);
                        bool                local = o.TimelineFor(src) == NetickInterpSource.Local;
                        int                 words = InterpKindInfo.Words(e.Kind);
                        int                 w     = behs[i].ObjectWord(e.LocalWord, e.Relevancy);
                        // A changed teleport counter (or parent) on this timeline's bracket snaps and clears prediction error.
                        bool snap = stepped || (tword >= 0 && from[s][slice + tword] != to[s][slice + tword]);
                        // A moving bracket keeps it awake. Equal pointers prove a still remote one (equal copies cost a frame); a local one
                        // spans two copies, so values are compared.
                        if (from[s] != to[s] && (!local || MemoryAllocation.Differs(from[s] + w, to[s] + w, words)))
                            stayActive = true;
                        // Mispredictions err only where predicted, ownership changes on either timeline; no error left emits as not correcting.
                        bool   correct = e.Correct && !Playback && behs[i].CorrectsErrors(local);
                        float* errSlot = err + e.RenderFloat;
                        bool   glides  = seed && correct && !snap && e.Kind != InterpKind.Discrete;
                        if (hadError && (snap || !correct || glides))
                            for (int c = 0; c < words; c++)
                                errSlot[c] = 0f;
                        if (glides)
                        {
                            Seed(behs[i], e, set, res + e.RenderFloat, errSlot, errSlot + o.RenderFloats, words);
                            awaiting   |= !local && !o.CachedStateOwner && from[s] == live;
                            stayActive = true;
                        }

                        // A state owner that changes the property every frame shows its current value.
                        float alpha  = snap || (local && o.CachedStateOwner && !behs[i].InterpolatesStateOwner(e)) ? 1f : al[s];
                        bool  hasErr = hadError && correct && AnyNonZero(errSlot, words);
                        DrawProperty(e, set, hasErr, from[s] + w, to[s] + w, res + e.RenderFloat, errSlot, alpha, dt);
                        if (hasErr && AnyNonZero(errSlot, words))
                            anyError = true;
                    }
                }

                if (SeedHandovers(seeds))
                    anyError = true;
            }
            finally
            {
                if (_seeds.Count > seeds)
                    _seeds.RemoveRange(seeds, _seeds.Count - seeds);
            }

            o.HasRenderError = anyError;
            if (anyError)
                stayActive = true;
            if (seed)
                o.Handover = awaiting && _drawTime - o.HandoverSince < HandoverWait ? Handover.AwaitBracket : Handover.None;
            return stayActive || Playback || (remote && AwaitsPlayback(o.Entity));
        }

        private unsafe void Seed(NetworkBehaviour b, in SmoothEntry e, in SmoothSettings set, float* res, float* err, float* drawn, int words)
        {
            for (int c = 0; c < words; c++)
                drawn[c] = res[c];
            CorrectionOf(e, set, out _, out float teleport);
            var seed = new HandoverSeed { Drawn = drawn, Out = res, Error = err, Kind = e.Kind, Threshold = teleport };
            seed.Supplied = b.HandoverBase(e, seed.Base);
            _seeds.Add(seed);
        }

        // After the object's draw: a gliding property shows what was drawn, its error the way to its end, unless past the teleport threshold.
        private unsafe bool SeedHandovers(int first)
        {
            bool seededError = false;
            for (int i = first; i < _seeds.Count; i++)
            {
                HandoverSeed s   = _seeds[i];
                float*       end = s.Supplied ? s.Base : s.Out;
                int          n   = InterpKindInfo.Words(s.Kind);
                SmoothMath.AccumulateError(s.Kind, s.Drawn, end, s.Error);
                bool snap = s.Threshold > 0f && SmoothMath.ErrorSize(s.Kind, s.Error) > s.Threshold;
                for (int c = 0; c < n; c++)
                    if (snap)
                        s.Error[c] = 0f;
                    else
                        s.Out[c] = s.Drawn[c];
                if (!snap && AnyNonZero(s.Error, n))
                    seededError = true;
            }

            _seeds.RemoveRange(first, _seeds.Count - first);
            return seededError;
        }

        private unsafe int Timeline(NetworkObject o, InterpolationSource src, int* live, int** from, int** to, float* al, bool* got, ref bool remote)
        {
            int s = (int)src;
            if (got[s])
                return s;
            NetickInterpSource timeline = o.TimelineFor(src);
            ResolveTimeline(o, timeline, live, out from[s], out to[s], out al[s]);
            remote |= timeline == NetickInterpSource.Remote;
            got[s] = true;
            return s;
        }

        // A decay of 0 leaves the error alone: a property this peer does not correct has exactly 0.
        private static unsafe void DrawProperty(in SmoothEntry e, in SmoothSettings set, bool correct, int* from, int* to, float* result, float* err, float alpha, float dt)
        {
            float decay = 0f, teleport = 0f;
            if (correct)
                CorrectionOf(e, set, out decay, out teleport);
            SmoothMath.Draw(e.Kind, from, to, alpha, e.Q, result, err, decay, teleport, dt);
        }

        private static unsafe bool AnyNonZero(float* p, int count)
        {
            for (int i = 0; i < count; i++)
                if (p[i] != 0f)
                    return true;
            return false;
        }

        // Resolve [Smooth]'s and the instance's "use the default" zeros. An instance's error threshold is in metres, so it covers the linear kinds.
        private static void CorrectionOf(in SmoothEntry e, in SmoothSettings set, out float decay, out float teleport)
        {
            decay    = set.Decay > 0f ? set.Decay : e.Decay > 0f ? e.Decay : DefaultCorrectionRate;
            teleport = set.Threshold > 0f && e.Kind != InterpKind.Quaternion && e.Kind != InterpKind.Angle ? set.Threshold
                     : e.TeleportThreshold > 0f ? e.TeleportThreshold : DefaultTeleport(e.Kind);
        }

        /// <summary>Unplayed received data keeps an object awake: a flat bracket only means equal records, and playback trails by its buffer.</summary>
        private bool AwaitsPlayback(NetickEntityId entity)
        {
            (Tick data, Tick head) = (World.RecvTick(entity), World.RenderTick(entity));
            return data.IsValid && head.IsValid && head + 1 < data;
        }

        // The default teleport threshold in the KIND'S UNITS: metres, quaternion radians, or degrees; one constant for both rotation kinds.
        private static float DefaultTeleport(InterpKind kind) => kind switch
        {
            InterpKind.Quaternion => DefaultTeleportAngle,
            InterpKind.Angle => DefaultTeleportAngle * (180f / 3.14159265f),
            _ => DefaultTeleportDistance,
        };

        /// <summary>The bracket of <paramref name="o"/> on one timeline (a replay's: its recording). When a remote timeline
        /// briefly runs dry under jitter or loss, holds the newest received remote snapshot so a predicted entity never
        /// snaps to its predicted <paramref name="live"/> state; otherwise falls back to <paramref name="live"/>.</summary>
        internal unsafe void ResolveTimeline(NetworkObject o, NetickInterpSource timeline, int* live, out int* from, out int* to, out float alpha)
        {
            NetickEntityId entity = o.Entity;
            NetickInterp   it;
            bool           found = Playback ? World.TrySample(entity, _sb.Replay.SampleTick, out it, NetickInterpSource.Remote)
                                    : World.TryInterpolate(entity, out it, timeline);
            if (found && it.From != IntPtr.Zero && it.To != IntPtr.Zero)
            {
                from  = (int*)it.From;
                to    = (int*)it.To;
                alpha = Playback ? _sb.Replay.Alpha : it.Alpha;
                return;
            }

            if (!Playback && timeline == NetickInterpSource.Remote && !o.CachedStateOwner && o.UsesLocalTimeline
                && o.Handover == Handover.None && TryLatestRemote(o, out int* latest))
            {
                from  = to = latest;
                alpha = 0f;
                return;
            }

            from  = to = live;
            alpha = 0f;
        }

        private unsafe bool TryLatestRemote(NetworkObject o, out int* state)
        {
            NetickEntityId entity = o.Entity;
            Tick           head   = FollowTick(o.StateOwner);
            if (head.IsValid && World.TrySample(entity, head - 1, out NetickInterp it, NetickInterpSource.Remote) && it.To != IntPtr.Zero)
            {
                state = (int*)it.To;
                return true;
            }

            Tick recv = World.RecvTick(entity);
            if (recv.IsValid && World.TrySample(entity, recv - 1, out it, NetickInterpSource.Remote) && it.To != IntPtr.Zero)
            {
                state = (int*)it.To;
                return true;
            }

            state = null;
            return false;
        }
    }
}
