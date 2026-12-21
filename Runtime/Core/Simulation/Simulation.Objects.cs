using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.SceneManagement;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    // Objects: registry and pools, spawning, binding, removal, references; then scene objects, the sandbox object,
    // nested objects and networked parents.
    internal sealed partial class Simulation
    {
        private NetworkObject[] _objects = new NetworkObject[256];
        private int             _objectCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NetworkObject ObjectAt(uint index) => index < (uint)_objects.Length ? _objects[index] : null;

        private void MapObject(uint index, NetworkObject no)
        {
            if (index >= (uint)_objects.Length)
                Array.Resize(ref _objects, Math.Max((int)index + 1, _objects.Length * 2));
            if (_objects[index] is null)
                _objectCount++;
            _objects[index] = no;
        }

        private void UnmapObject(uint index)
        {
            if (ObjectAt(index) is null)
                return;
            _objects[index] = null;
            _objectCount--;
        }

        private readonly Dictionary<int, NetworkObjectPool>           _pools    = new();
        private readonly Dictionary<NetworkObject, NetworkObjectPool> _poolOf   = new(ByReference<NetworkObject>.Comparer);
        private readonly HashSet<int>                                 _missing  = new();
        private readonly List<NetworkObject>                          _teardown = new();

        // Removal is two-phase: callbacks, then unbind, core removal and pooling. Reused lists: a wave allocates only past its high-water.
        private readonly List<NetworkObject> _localDespawns         = new();
        private readonly List<NetworkObject> _deferredLocalDespawns = new();
        private readonly List<NetworkObject> _remoteFinalization    = new();
        private bool                         _dispatchingLifecycle;
        private bool                         _finalizingLifecycle;

        internal event Action<NetworkObject> OnSpawned;
        internal event Action<NetworkObject> OnDespawned;
        internal event Action<NetworkObject> OnPredictedSpawnConfirmed;
        internal event Action<NetworkObject> OnPredictedSpawnRejected;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetBound(NetickEntityId entity, out NetworkObject o) => (o = ObjectAt(entity.Index)) is not null && o.Entity.Generation == entity.Generation;

        /// <summary>This peer authors the entity; never in a replay, whose seeded entities the core marks owned.</summary>
        private bool Owns(NetickEntityId entity) => !Playback && World.IsStateOwner(entity);

        private void Raise(Action<NetworkObject> ev, NetworkObject o)
        {
            try
            {
                ev?.Invoke(o);
            }
            catch (Exception e)
            {
                _sb.LogException(e, o);
            }
        }

        internal int ObjectCount => _objectCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool FindObject(uint index, out NetworkObject no) => (no = ObjectAt(index)) is not null;

        internal Dictionary<int, NetworkObjectPool>.ValueCollection Pools => _pools.Values;

        internal NetworkObject GetPrefab(string name)
        {
            if (FindKey(name) is { } keyed)
                return keyed.Prefab;
            foreach (var pool in _pools.Values)
                if (pool.Prefab && pool.Prefab.name == name)
                    return pool.Prefab;
            return null;
        }

        internal void RegisterPrefab(NetworkObject prefab, string key)
        {
            if (FindKey(key) is { } have)
            {
                if (ReferenceEquals(have.Prefab, prefab))
                    return;
                if (have.Prefab)
                    throw new InvalidOperationException($"'{have.Prefab.name}' is registered as '{key}': unregister it first.");
                RemovePool(have);
            }

            if (_poolOf.ContainsKey(prefab))
                throw new InvalidOperationException($"'{prefab.name}' is already registered, or in the prefab list: turn off Add To Prefab List on it.");
            var pool = new NetworkObjectPool(prefab, EntityTypes.Keyed(key, prefab, _sb.IncludeInactiveObjects), key);
            if (_pools.TryGetValue(pool.Type, out var clash))
                throw new InvalidOperationException($"The keys '{clash.Key}' and '{key}' have the same hash: change one of them.");
            AddPool(pool);
            if (_sb.HasWorld)
                _sb.RegisterLeave(pool);
            if (_unbound.Count > 0 && !_sb.SceneSystem.DeferProxies)
                BindDeferred();
        }

        internal bool UnregisterPrefab(string key)
        {
            if (!(FindKey(key) is { } pool))
                return false;
            RemovePool(pool);
            return true;
        }

        private NetworkObjectPool FindKey(string key)
        {
            foreach (var pool in _pools.Values)
                if (pool.Key != null && pool.Key == key)
                    return pool;
            return null;
        }

        private void AddPool(NetworkObjectPool pool)
        {
            _pools[pool.Type]        = pool;
            _poolOf[pool.Prefab]     = pool;
            pool.Prefab.PrefabTypeId = pool.Type;
        }

        private void RemovePool(NetworkObjectPool pool)
        {
            pool.DestroyFree();
            _pools.Remove(pool.Type);
            _poolOf.Remove(pool.Prefab);
        }

        private bool TryGetPool(NetworkObject prefab, out NetworkObjectPool pool)
            => _poolOf.TryGetValue(prefab, out pool) || (ReferenceEquals(prefab.Sandbox, _sb) && _pools.TryGetValue(prefab.PrefabTypeId, out pool));

        private bool CanBind(int type) => type == EntityTypes.SandboxObject || _pools.ContainsKey(type);

        internal void DestroyPool(NetworkObject prefab)
        {
            if (!TryGetPool(prefab, out var pool))
                return;
            pool.DestroyFree();
            pool.UsePool = false;
        }

        // Each input owner's objects, so a departing peer's are found without a full pass; checked against InputOwner on read.
        private List<NetworkObject>[] _drivenBy = Array.Empty<List<NetworkObject>>();

        internal void TrackDriver(NetworkObject o, NetworkPlayerId driver)
        {
            if (o.DrivenBy == driver)
                return;
            if (o.DrivenBy.IsValid)
                _drivenBy[o.DrivenBy.Id].SwapRemoveAt(o.DrivenIndex).DrivenIndex = o.DrivenIndex;
            (o.DrivenBy, o.DrivenIndex) = (driver, -1);
            if (!driver.IsValid)
                return;
            if (driver.Id >= _drivenBy.Length)
                Array.Resize(ref _drivenBy, Math.Max(driver.Id + 1, _drivenBy.Length * 2));
            List<NetworkObject> list = _drivenBy[driver.Id] ??= new List<NetworkObject>();
            o.DrivenIndex = list.Count;
            list.Add(o);
        }

        internal void CollectDrivenBy(uint peer, List<NetworkObject> into)
        {
            into.Clear();
            List<NetworkObject> list = peer < (uint)_drivenBy.Length ? _drivenBy[peer] : null;
            for (int i = 0; list != null && i < list.Count; i++)
                if (list[i].Alive && list[i].CachedStateOwner && list[i].InputOwner == (int)peer)
                    into.Add(list[i]);
        }

        internal NetworkObject Spawn(NetworkObject prefab, Vector3 position, Quaternion rotation, NetworkPlayerId inputOwner)
        {
            if (prefab == null)
                return Refused("Spawn ignored: prefab is null.");
            if (rotation is { x: 0f, y: 0f, z: 0f, w: 0f })
                rotation = Quaternion.identity; // default(Quaternion) is invalid
            if (!_sb.IsRunning)
                return Refused($"Spawn of '{prefab.name}' ignored: the sandbox is shutting down.");
            if (!TryGetPool(prefab, out var pool))
                return Refused($"Spawn of unregistered prefab '{prefab.name}' — add it to the prefab list, or register it.");
            var no = pool.Get(position, rotation, applyTransform: true);
            _sb.PlaceInSandbox(no.gameObject);
            no.CacheBehaviours(_sb.IncludeInactiveObjects);
            var entity = CreateEntity(no, no.PrefabTypeId, _sb.InterestManagement.InitialGroup(no, position));
            if (!BindLocal(no, entity, false, 0, 0, inputOwner))
                return null;
            BindNestedLocal(no, inputOwner);
            return no;
        }

        internal NetworkObject SpawnPredicted(NetworkObject prefab, ulong predictionKey, Vector3 position, Quaternion rotation)
        {
            if (prefab == null)
                return Refused("Predicted spawn ignored: prefab is null.");
            if (!_sb.IsRunning)
                return Refused($"Spawn of '{prefab.name}' ignored: the sandbox is shutting down.");
            if (!_predicting && !_sb.IsServer)
                return Refused("A spawn with a prediction key works on a predicting client or its server.");
            if (rotation is { x: 0f, y: 0f, z: 0f, w: 0f })
                rotation = Quaternion.identity;
            if (!TryGetPool(prefab, out var pool))
                return Refused($"Spawn of unregistered prefab '{prefab.name}' — add it to the prefab list, or register it.");
            if (prefab.GatherNested().Length > 0)
                throw new NotSupportedException($"'{prefab.name}' holds nested NetworkObjects, which a predicted spawn cannot create; spawn it without a prediction key.");
            // Layout first, so a resimulation returns the entity bound to this token without instantiating.
            prefab.CacheBehaviours(_sb.IncludeInactiveObjects);
            Tick           tick   = CurrentSimTick;
            int            group  = _predicting ? 0 : _sb.InterestManagement.GroupFor(prefab, position);
            NetickEntityId entity = _predicting
                ? World.CreatePredictedEntity(prefab.TotalStateWords * 4, pool.Type, _pacerConn, tick, new NetickSpawnPredictionKey(predictionKey),
                                              prefab.InputOwnerOnlyBytes, prefab.StateOwnerOnlyBytes)
                : CreateEntity(prefab, pool.Type, group, new NetickSpawnPredictionKey(predictionKey));
            if (!World.IsValidEntity(entity))
                return null;
            if (TryGetBound(entity, out var existing))
            {
                if (_predicting && World.IsPredictedSpawn(entity) && existing.PredictionResimFrame != _frameId)
                {
                    (existing.PredictionResimFrame, existing.Alive) = (_frameId, true);
                    existing.transform.SetPositionAndRotation(position, rotation);
                    World.State(entity).Clear();
                    existing.InvokeNetworkReset();
                    existing.InvokeReset();
                    existing.InvokeCapture();
                    existing.WriteSpawnPose();
                    if (existing.Runs)
                        _resimExec.Add(existing);
                }

                return existing;
            }

            var no = pool.Get(position, rotation, applyTransform: true);
            _sb.PlaceInSandbox(no.gameObject);
            no.CacheBehaviours(_sb.IncludeInactiveObjects);
            if (!_predicting)
                _sb.InterestManagement.RecordInitialArea(no, position, group);
            return BindLocal(no, entity, _predicting, tick, predictionKey, NetworkPlayerId.Invalid) ? no : null;
        }

        private NetworkObject Refused(string why)
        {
            _sb.LogWarning(why);
            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NetickEntityId CreateEntity(NetworkObject no, int type, int group, NetickSpawnPredictionKey? predictionKey = null)
            => World.CreateEntity(no.TotalStateWords * 4, type, group, predictionKey, no.InputOwnerOnlyBytes, no.StateOwnerOnlyBytes);

        private bool BindLocal(NetworkObject no, NetickEntityId entity, bool predicted, Tick predictionTick, ulong predictionKey, NetworkPlayerId inputOwner)
        {
            // A failed create returns the NULL handle; binding it would pile every failure onto index 0. Fail visibly instead.
            if (!World.IsValidEntity(entity))
            {
                _sb.LogError($"Spawn of '{no.name}' failed: Max Objects are alive, or its state ({no.TotalStateWords * 4} bytes) " +
                             $"does not fit in one State Allocator Block Size.");
                ReleaseToPool(no);
                return false;
            }
            // Evict an earlier generation at this recycled index; DrainEvents rejects its stale events by generation.
            if (ObjectAt(entity.Index) is { } stale)
            {
                if (stale.Alive)
                    Retire(stale);
                UnmapObject(entity.Index);
            }

            if (no.StateOwnerOnlyWords > 0)
                _sb.CheckStateOwnerOnlySnapshots(no);
            no.Bind(_sb, entity);
            no.SpawnedHere = true;
            AwaitFirstVisit(no, catchingUp: false);
            (no.SpawnPredictionParticipant, no.PredictionTick) = (predicted, predictionTick);
            (no.PredictionKey, no.PredictionResimFrame)        = (predictionKey, predicted ? _frameId : 0);
            MapObject(entity.Index, no);
            if (inputOwner.IsValid)
                World.SetInputOwner(entity, inputOwner);   // before NetworkStart, here and on every receiver
            no.RefreshOwnership(keepArea: true);
            OnActivationChanged(no);
            _sb.OnObjectBound(no);
            no.InvokeReset();
            AddSmooth(no);                              // render block, primed — so NetworkStart can read it
            AwakeObject(no);                            // a spawn wakes at once
            _spawned.Add(no);
            return true;
        }

        // Local spawns start at the tick's end (the next one's, outside a tick); a NetworkStart's spawns join the same drain.
        private readonly List<NetworkObject> _spawned = new();

        private void StartSpawned() => StartAll(_spawned);

        /// <summary>A batch's NetworkAwakes, its NetworkStarts, then OnInputOwnerChanged for those with an input owner; their spawns
        /// join the batch.</summary>
        private void StartAll(List<NetworkObject> batch)
        {
            bool hold = ReferenceEquals(batch, _awaitingStart);
            if (hold)
                _startBatch++;
            try
            {
                int reported = 0, woken = 0;
                for (int started = 0; started < batch.Count;)
                {
                    for (; started < batch.Count; started++)
                    {
                        if (woken < batch.Count)
                            ShowArrivals(batch, woken);
                        for (; woken < batch.Count; woken++)   // all of the batch is bound and wakes before the first starts
                            AwakeObject(batch[woken]);
                        if (started < batch.Count)
                            StartObject(batch[started]);
                    }

                    for (; reported < started && reported < batch.Count; reported++)   // a nested drain may have emptied it
                        if (batch[reported].Alive)
                            batch[reported].ReportInputOwner();
                }

                batch.Clear();
            }
            finally
            {
                if (hold)
                    _startBatch = Math.Max(0, _startBatch - 1);
            }
        }

        /// <summary>Received objects about to wake take the parents, then the poses, their state holds, so they start where their state owner
        /// had them; the frame's end applies the rest of their state.</summary>
        private void ShowArrivals(List<NetworkObject> batch, int from)
        {
            for (int i = from; i < batch.Count; i++)
                if (Arriving(batch[i]))
                    foreach (NetworkParentable p in batch[i].Parentables)
                        ApplyParent(p);
            bool placed = false;
            for (int i = from; i < batch.Count; i++)
                if (Arriving(batch[i]) && !batch[i].InterestHidden)
                    foreach (NetworkBehaviour b in batch[i].NetworkedBehaviours)
                        if (b is NetworkTransform t)
                        {
                            t.PlaceArrived();
                            placed = true;
                        }

            if (placed)
                _sb.SyncPhysicsTransforms();   // so colliders are there for the starts' queries
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Arriving(NetworkObject no) => no.AwakePending && no.Alive && !no.SpawnedHere;

        internal void OnActivationChanged(NetworkObject no)
        {
            if (!no.Alive || no.Retiring)
                return;
            bool active = no.gameObject.activeInHierarchy;
            if (Owns(no.Entity) && World.IsEnabled(no.Entity) != active)
                World.SetEnabled(no.Entity, active);
            RefreshExecution(no);
            if (active)
                WakeSmooth(no);
        }

        /// <summary>A proxy shows its state owner's enable state as its activation; a state owner publishes its own, but binding to an owned
        /// entity (from a departed host's snapshot) starts as it is. Unity forbids SetActive in OnEnable/OnDisable: only events and binding mirror.</summary>
        private void MirrorEnabled(NetworkObject no, bool binding = false)
        {
            if ((binding || !Owns(no.Entity)) && !no.IsPredictedSpawn && !no.IsSandboxObject && no.gameObject.activeSelf != World.IsEnabled(no.Entity))
                no.gameObject.SetActive(!no.gameObject.activeSelf);
            OnActivationChanged(no);
        }

        internal void Despawn(NetworkObject no)
        {
            if (no == null || !no.Alive || no.Retiring || !World.IsValidEntity(no.Entity))
                return;
            if (!no.IsStateOwner && !no.IsPredictedSpawn)
                throw new InvalidOperationException("Only the state owner may Despawn an object.");
            if (no.NestedRoot != null)
                throw new InvalidOperationException($"'{no.name}' is nested in '{no.NestedRoot.name}': despawn the root.");
            if (no.IsSandboxObject)
                throw new InvalidOperationException("The sandbox object lives as long as its sandbox.");
            var list = _finalizingLifecycle ? _deferredLocalDespawns : _localDespawns;
            PrepareDespawn(no);
            list.Add(no);
            if (no.Nested != null)
                foreach (NetworkObject child in no.Nested)
                    if (child.Alive && !child.Retiring && World.IsValidEntity(child.Entity) && Owns(child.Entity))
                    {
                        PrepareDespawn(child);
                        list.Add(child);
                    }
        }

        internal void DrainEvents()
        {
            var batch = World.BeginEventBatch();
            int count = batch.Count;
            if (count == 0 && _localDespawns.Count == 0)
            {
                World.EndEventBatch(ref batch);
                return;
            }

            _dispatchingLifecycle = true;
            try
            {
                // Disable the whole departing wave first, bindings kept; learn the scene state so this batch's proxies know their scene.
                for (int i = 0; i < count; i++)
                {
                    if (!World.TryGetEvent(in batch, i, out var pending))
                        continue;
                    if (pending.Type == NetickEventType.Despawned || pending.Type == NetickEventType.PredictedSpawnRejected)
                        PrepareTerminalObjects(pending.Entity);
                    else if (pending.Type == NetickEventType.Spawned && pending.EntityType == EntityTypes.SceneState)
                        _sb.SceneSystem.OnStateEntity(pending.Entity);
                }

                BeginStarts();
                for (int i = 0; i < count; i++)
                {
                    if (!World.TryGetEvent(in batch, i, out NetickEvent ev))
                        continue;
                    try
                    {
                        switch (ev.Type)
                        {
                            case NetickEventType.Spawned:
                                SpawnProxy(ev);
                                break;
                            case NetickEventType.PredictedSpawnConfirmed:
                                if (TryGetBound(ev.Entity, out var confirmed))
                                {
                                    (confirmed.PredictionTick, confirmed.PredictionKey) = (ev.PredictionTick, ev.PredictionKey.Value);
                                    _sb.OnObjectIdentified(confirmed);
                                    confirmed.RefreshOwnership();
                                    MirrorEnabled(confirmed);
                                    WakeSmooth(confirmed);
                                    Raise(OnPredictedSpawnConfirmed, confirmed);
                                }
                                break;
                            case NetickEventType.PredictedSpawnRejected:
                                if (TryGetBound(ev.Entity, out var rejected) && rejected.Alive)
                                    Retire(rejected, OnPredictedSpawnRejected);
                                break;
                            case NetickEventType.Despawned:
                                ForgetInputRing(in ev);
                                _sb.SceneSystem.OnStateEntityGone(ev.Entity);
                                _sb.OnMembershipEntityGone(ev.Entity);
                                _sb.OnPresenceEntityGone(ev.Entity, ev.EntityType);
                                if (UnboundEvent(ev))
                                    break;
                                // By generation: an OLD incarnation's event must not kill a NEW object at a recycled index.
                                if (TryGetBound(ev.Entity, out var d) && d.Alive)
                                    Retire(d);
                                break;
                            case NetickEventType.InterestChanged:
                                // NOT a despawn — the proxy stays alive, just leaves the execution lists while frozen (no fresh state, no callbacks).
                                if (UnboundEvent(ev))
                                    break;
                                if (TryGetBound(ev.Entity, out var vo))
                                {
                                    bool was = vo.InterestHidden;
                                    vo.InterestHidden = !ev.Visible;
                                    RefreshExecution(vo);
                                    WakeSmooth(vo);
                                    if (was && ev.Visible)
                                        CatchUpOnInterest(vo);
                                    if (was != vo.InterestHidden && !vo.StartPending)
                                        TellInterest(vo, ev.Visible);
                                }
                                break;
                            case NetickEventType.EnabledChanged:
                                if (UnboundEvent(ev))
                                    break;
                                if (TryGetBound(ev.Entity, out var en) && en.Alive)
                                    MirrorEnabled(en);
                                break;
                            case NetickEventType.StateOwnerChanged:
                                if (TryGetBound(ev.Entity, out var oc))
                                {
                                    bool wasLocal = oc.UsesLocalTimeline, wasOwner = oc.CachedStateOwner;
                                    oc.RefreshOwnership();
                                    if (oc.CachedStateOwner)
                                    {
                                        if (_takingOver && oc.CatchUpOnReceive)
                                        {
                                            oc.CatchingUp                    = true;
                                            _pendingChanges[oc.Entity.Index] = new PendingChange { Generation = oc.Entity.Generation, DataTick = World.RecvTick(oc.Entity) };
                                        }

                                        oc.CatchUpOnReceive = false;   // its state is this peer's own now: none arrives to catch up on
                                    }
                                    OnStateOwnershipChanged(oc);
                                    MirrorEnabled(oc);
                                    // Ownership picks Auto's TIMELINE, so what renders can change without a receive or write.
                                    if (wasLocal != oc.UsesLocalTimeline || wasOwner != oc.CachedStateOwner)
                                        HandOver(oc, wasOwner);
                                    WakeSmooth(oc);
                                    TellOwner(oc, input: false);
                                }
                                break;
                            case NetickEventType.StateOwnershipRequested:
                                if (TryGetBound(ev.Entity, out var asked) && asked.Alive && !asked.IsNested)
                                    AnswerRequest(asked, NetworkPlayerId.FromNative(ev.Peer));
                                break;
                            case NetickEventType.StateOwnershipRefused:
                            case NetickEventType.StateOwnershipRequestLapsed:
                                if (TryGetBound(ev.Entity, out var refused))
                                {
                                    refused.AwaitsClaim = false;
                                    if (refused.Alive && !refused.IsNested)
                                        refused.InvokeStateOwnershipRefused(ev.Type == NetickEventType.StateOwnershipRefused ? StateOwnershipRefusal.Refused
                                                                                                                           : StateOwnershipRefusal.Lapsed);
                                }
                                break;
                            case NetickEventType.InputOwnerChanged:
                                if (TryGetBound(ev.Entity, out var io))
                                {
                                    bool wasLocal = io.UsesLocalTimeline;
                                    OnInputOwnerChanged(io, NetworkPlayerId.FromNative(ev.PreviousInputOwner), NetworkPlayerId.FromNative(ev.InputOwner));
                                    if (wasLocal != io.UsesLocalTimeline)
                                        HandOver(io, io.CachedStateOwner);
                                    WakeSmooth(io);          // as for ownership; OnInputOwnerChanged set CachedInputOwner first
                                    TellOwner(io, input: true);
                                }
                                break;
                        }
                    }
                    catch (Exception e)
                    {
                        _sb.LogException(e);
                    }
                }

                EndStarts();
                RetireWave();
            }
            finally
            {
                World.EndEventBatch(ref batch);
                EndWave();
            }
        }

        // Prefab types are answered by the core unless set to Explicit; a scene object's own setting is applied here.
        private static void AnswerRequest(NetworkObject o, NetworkPlayerId requester)
        {
            switch (o.Sandbox.RequestPolicy(o.StateOwnershipRequests))
            {
                case NetickStateOwnershipRequests.Grant:
                    o.GrantStateOwnership(requester);
                    break;
                case NetickStateOwnershipRequests.Refuse:
                    o.RefuseStateOwnership(requester);
                    break;
                default:
                    o.InvokeStateOwnershipRequested(requester);
                    break;
            }
        }

        private void PrepareTerminalObjects(NetickEntityId entity)
        {
            if (TryGetBound(entity, out var obj))
            {
                obj.Retiring = true;
                _sb.Objects.Remove(obj);
            }
        }

        private void PrepareDespawn(NetworkObject no)
        {
            if (StartObject(no))   // it leaves before it would have started: it still starts before it is destroyed
                no.ReportInputOwner();
            (no.Alive, no.Retiring, no.Running) = (false, true, false);
            _sb.Objects.Remove(no);
            _exec.Remove(no);
            _ownedExec.Remove(no);
            OnProxyDespawned(no);
        }

        private void Retire(NetworkObject no, Action<NetworkObject> also = null)
        {
            PrepareDespawn(no);
            no.InvokeDestroy();
            Raise(also, no);
            Raise(OnDespawned, no);
            if (_dispatchingLifecycle)
                _remoteFinalization.Add(no);
            else
                FinalizeObject(no, destroyCore: false);
        }

        // The wave's local despawns get their callbacks, which may grow it; nothing is released until all have run.
        private void RetireWave()
        {
            for (int i = 0; i < _localDespawns.Count; i++)
            {
                _localDespawns[i].InvokeDestroy();
                Raise(OnDespawned, _localDespawns[i]);
            }

            _finalizingLifecycle = true;
            try
            {
                for (int i = 0; i < _remoteFinalization.Count; i++)
                    FinalizeObject(_remoteFinalization[i], destroyCore: false);
                for (int i = 0; i < _localDespawns.Count; i++)
                    FinalizeObject(_localDespawns[i], destroyCore: true);
            }
            finally
            {
                _finalizingLifecycle = false;
            }
        }

        // Despawns asked for while the wave was being released wait for the next one.
        private void EndWave()
        {
            _dispatchingLifecycle = false;
            _remoteFinalization.Clear();
            _localDespawns.Clear();
            _localDespawns.AddRange(_deferredLocalDespawns);
            _deferredLocalDespawns.Clear();
        }

        private void FinalizeObject(NetworkObject no, bool destroyCore)
        {
            ReleaseHeld(no);   // before its instance is pooled or destroyed
            _sb.OnObjectUnbound(no);
            no.Unbind();
            RemoveSmooth(no);
            if (destroyCore && World.IsValidEntity(no.Entity))
                World.DestroyEntity(no.Entity);
            if (ReferenceEquals(ObjectAt(no.Entity.Index), no))
                UnmapObject(no.Entity.Index);
            ReleaseToPool(no);
        }

        private void FlushLocalDespawns()
        {
            if (_localDespawns.Count == 0 || _dispatchingLifecycle)
                return;
            _dispatchingLifecycle = true;
            try
            {
                RetireWave();
            }
            finally
            {
                EndWave();
            }
        }

        private void SpawnProxy(in NetickEvent ev)
        {
            switch (ev.EntityType)
            {
                case var type when EntityTypes.IsInput(type):
                    RememberInputRing(in ev);
                    return;
                case EntityTypes.SceneState:
                    _sb.SceneSystem.OnStateEntity(ev.Entity);
                    return;
                case EntityTypes.Membership:
                    _sb.OnMembershipEntity(ev.Entity);
                    return;
                case EntityTypes.Presence:
                    _sb.OnPresenceEntity(ev.Entity);
                    return;
            }

            if (ObjectAt(ev.Entity.Index) is { } existing)
            {
                if (existing.Entity.Generation == ev.Entity.Generation)
                    return;
                // stale corpse from a recycled index — evict, then spawn the new incarnation normally
                if (existing.Alive)
                    Retire(existing);
                UnmapObject(ev.Entity.Index);
            }

            ForgetUnbound(ev.Entity.Index);
            if (EntityTypes.IsNested(ev.EntityType, out _, out _))
            {
                BindOrParkNested(ev.Entity, ev.EntityType, hidden: false, deferred: false);
                return;
            }

            if (ParkOrBindScene(ev))
                return;
            BindPrefabProxy(ev.Entity, ev.EntityType, ev.PredictionTick, ev.PredictionKey.Value, hidden: false, deferred: false);
        }

        private void BindPrefabProxy(NetickEntityId entity, int type, Tick predictionTick, ulong predictionKey, bool hidden, bool deferred)
        {
            if (type == EntityTypes.SandboxObject || !_pools.TryGetValue(type, out var pool))
            {
                if (type == EntityTypes.SandboxObject)
                    BindSandboxObject(entity, hidden, deferred);
                else
                    _sb.LogWarning($"Spawn of unregistered prefab type {type}");
                return;
            }

            var no = pool.Get(default, Quaternion.identity, applyTransform: false);
            _sb.PlaceInSandbox(no.gameObject);
            no.CacheBehaviours(_sb.IncludeInactiveObjects);
            // Every accessor indexes the entity by this prefab's layout: one the remote made smaller (another build) would be read and written past its end.
            if (World.StateBytes(entity) < no.TotalStateWords * 4)
            {
                _sb.LogError($"Entity of prefab type {type} holds {World.StateBytes(entity)} state bytes; " +
                               $"'{pool.Prefab.name}' needs {no.TotalStateWords * 4} here. The peers disagree on its layout.");
                pool.Release(no);
            }
            else
                BindProxyInstance(no, entity, predictionTick, predictionKey, hidden, deferred);
        }

        private void BindProxyInstance(NetworkObject no, NetickEntityId entity, Tick predictionTick, ulong predictionKey, bool hidden, bool deferred)
        {
            no.Bind(_sb, entity);   // it runs once it starts, after the rest of its batch
            // What was already there when this peer joined its source is caught up on, as is what a successor recovers.
            AwaitFirstVisit(no, Playback ? _sb.Replay.Seeked : World.ArrivedInFirstTick(entity) || (_takingOver && World.IsStateOwner(entity)));
            no.ApplySpawnPose();
            if (predictionTick.IsValid)
                (no.PredictionTick, no.PredictionKey) = (predictionTick, predictionKey);
            MapObject(entity.Index, no);
            no.RefreshOwnership();
            no.InterestHidden = hidden;
            MirrorEnabled(no, binding: true);
            _sb.OnObjectBound(no);
            AddSmooth(no);
            RefreshPredictedByAll(no);
            if (deferred && no.InputOwner is { IsValid: true } inputOwner)
                OnInputOwnerChanged(no, NetworkPlayerId.Invalid, inputOwner);
            BeginStarts();                              // the root's nested objects that came first wake and start after it
            _awaitingStart.Add(no);                     // it wakes once its whole batch is bound
            BindWaitingNested(no);
            EndStarts();
        }

        // Proxies arriving together all bind before any wakes or starts, so NetworkAwake and NetworkStart find, and references resolve, every
        // object of its tick.
        private int                          _startBatch;
        private readonly List<NetworkObject> _awaitingStart = new();

        internal void BeginStarts() => _startBatch++;

        internal void EndStarts()
        {
            if (_startBatch > 0)
                _startBatch--;
            if (_startBatch == 0 && !_predicting)
                StartAll(_awaitingStart);
        }

        // A predicting client holds arrivals until its rollback, so starts and interest and owner changes see server state.
        private readonly List<(NetworkObject o, bool visible)> _heldInterest = new();
        private readonly List<NetworkObject>                   _heldOwners   = new();

        private void TellInterest(NetworkObject o, bool visible)
        {
            if (_predicting)
                _heldInterest.Add((o, visible));
            else
                _sb.RaiseInterestChanged(o, visible);
        }

        private void TellOwner(NetworkObject o, bool input)
        {
            if (_predicting)
                _heldOwners.Add(o);
            else if (input)
                o.ReportInputOwner();
            else
                o.ReportStateOwner();
        }

        private void TellArrivals()
        {
            StartAll(_awaitingStart);
            for (int i = 0; i < _heldInterest.Count; i++)
                if (_heldInterest[i].o.Alive)
                    _sb.RaiseInterestChanged(_heldInterest[i].o, _heldInterest[i].visible);
            for (int i = 0; i < _heldOwners.Count; i++)
                if (_heldOwners[i].Alive)
                {
                    _heldOwners[i].ReportStateOwner();
                    _heldOwners[i].ReportInputOwner();
                }

            _heldInterest.Clear();
            _heldOwners.Clear();
            _sb.TellJoins();
        }

        // Join the simulation, then NetworkStart; a local spawn is captured so its first replication has its pose. False if started.
        private bool StartObject(NetworkObject no)
        {
            AwakeObject(no);   // one leaving before its batch woke wakes first
            if (!no.StartPending)
                return false;
            no.StartPending = false;
            RefreshExecution(no);
            no.InvokeStart();
            if (no.SpawnedHere)
            {
                no.SpawnedHere = false;
                no.InvokeCapture();
                no.WriteSpawnPose();
                if (no.SpawnPredictionParticipant && _predicting)
                    JoinResim(no);                      // it resimulates before it has an input owner
            }

            Raise(OnSpawned, no);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AwakeObject(NetworkObject no)
        {
            if (no.AwakePending)
            {
                no.AwakePending = false;
                no.InvokeAwake();
            }
        }

        /// <summary>Tear down every object while the world lives. <paramref name="despawned"/>: the sandbox goes on, so each despawn is told;
        /// at shutdown NetworkDestroy runs only with InvokeDestroyOnShutdown.</summary>
        internal void TeardownObjects(bool despawned = false)
        {
            bool destroyCallbacks = despawned || _sb.InvokeDestroyOnShutdown;
            FlushLocalDespawns();
            // A copy: callbacks run below, and nothing they do may change the set being walked.
            _teardown.Clear();
            for (int i = 0; i < _objects.Length; i++)
                if (_objects[i] is { } bound)
                    _teardown.Add(bound);
            foreach (var no in _teardown)
                (no.Alive, no.Retiring) = (false, true);
            foreach (var no in _teardown)
            {
                bool started = !no.StartPending;   // a spawn still waiting for the end of its tick never started
                no.InvokeDestroy(destroyCallbacks && started);
                if (despawned && started)
                    Raise(OnDespawned, no);
                // shutdown: destroy for real, don't pool; scene objects stay with their scene
                if (no && !no.IsSceneObject && !no.IsSandboxObject)
                    UnityEngine.Object.Destroy(no.gameObject);
            }

            foreach (var no in _teardown)
            {
                no.Unbind();
                RemoveSmooth(no);
                _sb.OnObjectUnbound(no);
            }

            _teardown.Clear();
            Array.Clear(_objects, 0, _objects.Length);
            _objectCount = 0;
            _spawned.Clear();
            _awaitingStart.Clear();
            _heldInterest.Clear();
            _heldOwners.Clear();
            ClearParents();
            _unbound.Clear();
            _unboundScene.Clear();
            _nestedWaiting.Clear();
            _exec.Clear();
            _ownedExec.Clear();
            TeardownScripts(destroyCallbacks);
            ClearResim();
            _pendingReferences.Clear();
            for (int i = 0; i < _claims.Count; i++)
                _claims[i].AwaitsClaim = false;
            _claims.Clear();
            for (int i = 0; i < _toApply.Count; i++)
                _toApply[i].ApplyQueued = false;
            _toApply.Clear();
            TeardownOnChanged();
            foreach (var pool in _pools.Values)
                pool.DestroyFree(); // + the inactive reserve (scene may not unload if last)
        }

        private void ReleaseToPool(NetworkObject no)
        {
            if (no.NestedRoot != null || no.IsSandboxObject)
                return;   // its GameObject is part of the root's instance, or the sandbox's, which go with them
            if (_pools.TryGetValue(no.PrefabTypeId, out var pool))
                pool.Release(no);
            else
                UnityEngine.Object.Destroy(no.gameObject);
        }

        internal void InitializePool(NetworkObject prefab, int preloadAmount, bool hideInactive)
        {
            if (!TryGetPool(prefab, out var pool))
            {
                _sb.LogWarning($"InitializePool for unregistered prefab '{prefab.name}'.");
                return;
            }

            (pool.UsePool, pool.HideUnspawned) = (true, hideInactive);
            pool.Preload(preloadAmount);
        }

        internal bool FindObject(NetId id, out NetworkObject no)
        {
            if (id.LocalIndex != 0 && World.Find(id) is var live && World.IsValidEntity(live) && (no = ObjectAt(live.Index)) is not null &&
                no.Entity.Generation == live.Generation && no.Alive && !no.Retiring)
                return true;
            no = null;
            return false;
        }

        internal unsafe bool WriteReference(int* at, UnityEngine.Object target)
        {
            var           behaviour = target as NetworkBehaviour;
            NetworkObject o         = behaviour is null ? target as NetworkObject : behaviour.Object;
            if (o is null || !ReferenceEquals(o.Sandbox, _sb) || !o.Alive || o.Retiring || !o.IsValid)
                return false;
            *(NetId*)at = o.NetId;
            if (!(behaviour is null))
                at[3] = behaviour.BehaviourId;
            return true;
        }

        /// <summary>A reference assigned in the inspector is written when the object holding it spawns. If the target
        /// has not spawned yet, the write waits here for it.</summary>
        private struct PendingReference
        {
            public NetworkBehaviour   Source;
            public int                Serial, LocalByte;
            public Relevancy          Relevancy;
            public UnityEngine.Object Target;
        }

        private readonly List<PendingReference> _pendingReferences = new();

        internal void AwaitReference(NetworkBehaviour source, int localByte, Relevancy relevancy, UnityEngine.Object target)
            => _pendingReferences.Add(new PendingReference
            {
                Source    = source,
                Serial    = source.Object.BindSerial,
                LocalByte = localByte,
                Relevancy = relevancy,
                Target    = target,
            });

        internal unsafe void ResolveReferencesTo(NetworkObject bound)
        {
            for (int i = _pendingReferences.Count - 1; i >= 0; i--)
            {
                PendingReference r      = _pendingReferences[i];
                NetworkObject    holder = r.Source.Object;
                if (!(holder is null) && holder.BindSerial == r.Serial && holder.Alive)
                {
                    var           behaviour = r.Target as NetworkBehaviour;
                    NetworkObject target    = behaviour is null ? r.Target as NetworkObject : behaviour.Object;
                    if (!ReferenceEquals(target, bound))
                        continue;
                    int* state = r.Source.SliceBasePtr(r.Relevancy);
                    int* at    = state == null ? null : (int*)((byte*)state + r.LocalByte);
                    if (at != null && at[1] == 0 && !WriteReference(at, r.Target))
                        continue;
                }

                _pendingReferences.SwapRemoveAt(i);
            }
        }

        internal const int SceneHeaderWords = 2;   // scene object header: load id, object id

        /// <summary>A scene or nested object's header: the last words of the state every peer receives, found from the entity's sizes
        /// before the object is known. Null when the entity holds fewer.</summary>
        internal static unsafe int* EntityHeader(NetickWorld world, NetickEntityId entity, int words)
        {
            int* s      = (int*)world.StatePtr(entity);
            int  shared = (world.StateBytes(entity) - world.InputOwnerOnlyBytes(entity) - world.StateOwnerOnlyBytes(entity)) / 4;
            return s == null || shared < words ? null : s + shared - words;
        }

        /// <summary>A remote entity with no GameObject yet: it arrived before its scene was ready, or its prefab registered.</summary>
        private struct Unbound
        {
            public NetickEntityId Entity;
            public int            Type;
            public Tick           PredictionTick;
            public ulong          PredictionKey;
            public bool           Hidden;
            public bool           IsScene;
            public SceneObjectKey Key;
            public bool           IsNested;
        }

        private readonly Dictionary<uint, Unbound>        _unbound        = new();
        private readonly Dictionary<SceneObjectKey, uint> _unboundScene   = new();
        private readonly List<uint>                       _unboundScratch = new();

        internal bool IsPrefabTemplate(NetworkObject no) => _poolOf.ContainsKey(no);

        internal void RegisterSceneObject(NetworkObject no, int loadId)
        {
            no.CacheBehaviours(_sb.IncludeInactiveObjects, SceneHeaderWords);
            var entity = CreateEntity(no, EntityTypes.SceneObject, _sb.InterestManagement.InitialGroup(no, no.transform.position));
            if (!World.IsValidEntity(entity))
            {
                _sb.LogError($"Scene object '{no.name}' could not be networked ({no.TotalStateWords} words) " +
                               "— out of MaxEntities, or larger than one StateBlockBytes block.", no);
                return;
            }

            SceneSystem.WriteKey(World, entity, loadId, no.SceneId);
            BindLocal(no, entity, false, 0, 0, NetworkPlayerId.Invalid);
        }

        private bool ParkOrBindScene(in NetickEvent ev)
        {
            var scenes = _sb.SceneSystem;
            if (ev.EntityType == EntityTypes.SceneObject)
            {
                var key = SceneSystem.ReadKey(World, ev.Entity);
                if (scenes.TryGetPending(key, out var no))
                    BindSceneObject(no, ev.Entity, hidden: false, deferred: false);
                else
                    Park(ev, true, key);
                return true;
            }

            bool known = CanBind(ev.EntityType);
            if (known && !scenes.DeferProxies)
                return false;
            if (!known && _missing.Add(ev.EntityType))
                _sb.LogWarning("An object arrived whose prefab is not registered here, or differs here. It appears once that prefab is registered.");
            Park(ev, false, default);
            return true;
        }

        private void Park(in NetickEvent ev, bool isScene, SceneObjectKey key)
        {
            ForgetUnbound(ev.Entity.Index);
            _unbound[ev.Entity.Index] = new Unbound
            {
                Entity         = ev.Entity,
                Type           = ev.EntityType,
                PredictionTick = ev.PredictionTick,
                PredictionKey  = ev.PredictionKey.Value,
                IsScene        = isScene,
                Key            = key,
            };
            if (isScene)
                _unboundScene[key] = ev.Entity.Index;
        }

        private void ForgetUnbound(uint index)
        {
            if (!_unbound.TryGetValue(index, out var u))
                return;
            _unbound.Remove(index);
            if (u.IsScene && _unboundScene.TryGetValue(u.Key, out var at) && at == index)
                _unboundScene.Remove(u.Key);
            if (u.IsNested)
                _nestedWaiting.Remove(index);
        }

        private bool UnboundEvent(in NetickEvent ev)
        {
            if (!_unbound.TryGetValue(ev.Entity.Index, out var u) || u.Entity.Generation != ev.Entity.Generation)
                return false;
            if (ev.Type == NetickEventType.Despawned)
                ForgetUnbound(ev.Entity.Index);
            else if (ev.Type == NetickEventType.InterestChanged)
            {
                u.Hidden                  = !ev.Visible;
                _unbound[ev.Entity.Index] = u;
            }

            return true;
        }

        internal void TryBindScene(NetworkObject no, SceneObjectKey key)
        {
            if (!_unboundScene.TryGetValue(key, out uint index) || !_unbound.TryGetValue(index, out var u))
                return;
            ForgetUnbound(index);
            if (World.IsValidEntity(u.Entity))
                BindSceneObject(no, u.Entity, u.Hidden, deferred: true);
        }

        internal void BindDeferred()
        {
            BeginStarts();
            try
            {
                var ready = new List<uint>();   // its own: a callback below may register a prefab
                foreach (var kv in _unbound)
                    if (!kv.Value.IsScene && !kv.Value.IsNested && CanBind(kv.Value.Type))
                        ready.Add(kv.Key);
                for (int i = 0; i < ready.Count; i++)
                {
                    if (!_unbound.TryGetValue(ready[i], out var u))
                        continue;
                    ForgetUnbound(ready[i]);
                    if (World.IsValidEntity(u.Entity))
                        BindPrefabProxy(u.Entity, u.Type, u.PredictionTick, u.PredictionKey, u.Hidden, deferred: true);
                }

                ready.Clear();
                foreach (var kv in _unbound)
                    if (kv.Value.IsScene)
                        ready.Add(kv.Key);
                for (int i = 0; i < ready.Count; i++)
                    if (_unbound.TryGetValue(ready[i], out var u) && _sb.SceneSystem.TryGetPending(u.Key, out var no))
                        TryBindScene(no, u.Key);
            }
            finally
            {
                EndStarts();
            }
        }

        internal void DropUnboundScenes(Predicate<int> dropLoadId)
        {
            _unboundScratch.Clear();
            foreach (var kv in _unbound)
                if (kv.Value.IsScene && dropLoadId(kv.Value.Key.LoadId))
                    _unboundScratch.Add(kv.Key);
            for (int i = 0; i < _unboundScratch.Count; i++)
                ForgetUnbound(_unboundScratch[i]);
        }

        private void BindSceneObject(NetworkObject no, NetickEntityId entity, bool hidden, bool deferred)
        {
            no.CacheBehaviours(_sb.IncludeInactiveObjects, SceneHeaderWords);
            // As for a prefab: a layout larger than the entity would be read and written past its end.
            if (World.StateBytes(entity) < no.TotalStateWords * 4)
                _sb.LogError($"Scene object '{no.name}' holds {World.StateBytes(entity)} state bytes; it needs {no.TotalStateWords * 4} here. The peers disagree on its layout.", no);
            else
                BindProxyInstance(no, entity, Tick.Invalid, 0, hidden, deferred);
        }

        internal void RemoveForSceneChange(bool despawnOwned)
        {
            var wave = new List<NetworkObject>();
            for (int i = 0; i < _objects.Length; i++)
                if (_objects[i] is { } no && no.Alive && (no.IsSceneObject || (despawnOwned && !no.IsPersistent && OwnedHere(no))))
                    wave.Add(no);
            RemoveObjects(wave);
        }

        private bool OwnedHere(NetworkObject no) => Owns(no.Entity) || World.IsPredictedSpawn(no.Entity);

        /// <summary>One wave, callbacks first: owned objects despawn for everyone, proxies only unbind here.</summary>
        internal void RemoveObjects(List<NetworkObject> objects)
        {
            var wave = new List<NetworkObject>(objects.Count);
            for (int i = 0; i < objects.Count; i++)
            {
                var no = objects[i];
                if (no == null || !no.Alive || no.Retiring)
                    continue;
                PrepareDespawn(no);
                wave.Add(no);
            }

            if (wave.Count == 0)
                return;
            bool nested        = _dispatchingLifecycle;
            bool wasFinalizing = _finalizingLifecycle;
            _dispatchingLifecycle = true;
            try
            {
                for (int i = 0; i < wave.Count; i++)
                {
                    wave[i].InvokeDestroy();
                    Raise(OnDespawned, wave[i]);
                }

                _finalizingLifecycle = true;
                try
                {
                    for (int i = 0; i < wave.Count; i++)
                        FinalizeObject(wave[i], destroyCore: OwnedHere(wave[i]));
                }
                finally
                {
                    _finalizingLifecycle = wasFinalizing;
                }
            }
            finally
            {
                _dispatchingLifecycle = nested;
                if (!nested && _deferredLocalDespawns.Count > 0)
                {
                    _localDespawns.AddRange(_deferredLocalDespawns);
                    _deferredLocalDespawns.Clear();
                }
            }

            if (!nested)
                FlushLocalDespawns();
        }

        internal void MoveObjectsInto(Scene target, List<SandboxScene> from)
        {
            for (int o = 0; o < _objects.Length; o++)
            {
                NetworkObject no = _objects[o];
                if (no == null || no.transform.parent != null || no.gameObject.scene == target)
                    continue;
                var scene = no.gameObject.scene;
                for (int i = 0; i < from.Count; i++)
                    if (from[i].Scene == scene)
                    {
                        SceneManager.MoveGameObjectToScene(no.gameObject, target);
                        break;
                    }
            }

            // Free pooled instances live in those scenes too and would be destroyed with them.
            foreach (var pool in _pools.Values)
                pool.MoveFreeInto(target, from);
        }

        // The sandbox's own GameObject, networked when its prefab has network behaviours, for session state (a match manager). The session host
        // networks it at startup; other peers bind theirs when that state arrives.

        internal NetworkObject SandboxObject { get; private set; }

        internal void PrepareSandboxObject(GameObject go)
        {
            if (go.GetComponentInChildren<NetworkBehaviour>(true) == null)
                return;
            bool added = !go.TryGetComponent(out NetworkObject no);
            if (added)
                no = go.AddComponent<NetworkObject>();
            no.MakeSandboxObject(added);
            SandboxObject = no;
        }

        internal void RegisterSandboxObject()
        {
            NetworkObject no = SandboxObject;
            if (no == null || no.Alive)
                return;
            LayOutSandboxObject(no);
            NetickEntityId entity = CreateEntity(no, EntityTypes.SandboxObject, _sb.InterestManagement.InitialGroup(no, Vector3.zero));
            BindLocal(no, entity, false, 0, 0, NetworkPlayerId.Invalid);
        }

        private void BindSandboxObject(NetickEntityId entity, bool hidden, bool deferred)
        {
            NetworkObject no = SandboxObject;
            if (no == null)
            {
                _sb.LogWarning("The session has a sandbox object, but this sandbox's prefab has no network behaviours.");
                return;
            }

            if (no.Alive)
                return;
            LayOutSandboxObject(no);
            if (World.StateBytes(entity) < no.TotalStateWords * 4)
                _sb.LogError($"The sandbox object holds {World.StateBytes(entity)} state bytes; this sandbox prefab needs " +
                               $"{no.TotalStateWords * 4}. The peers' sandbox prefabs disagree.");
            else
                BindProxyInstance(no, entity, Tick.Invalid, 0, hidden, deferred);
        }

        private static void LayOutSandboxObject(NetworkObject no)
        {
            no.CacheBehaviours(includeInactive: true);              // the sandbox prefab, whole, on every peer
            no.Listeners = Array.Empty<NetworkEventsListener>();
        }

        // NetworkObjects nested in a prefab: entities spawned with the root by its state owner. Their header holds the root's id, so a
        // receiver binds them into the root's instance, waiting for the root if needed.

        internal const int NestedHeaderWords = 3;   // the root's NetId

        private readonly RootWaiters _nestedWaiting = new();

        private sealed class RootWaiters
        {
            private const uint None = uint.MaxValue;

            private struct Node
            {
                public NetId Root;
                public uint  Prev, Next;
            }

            private readonly Dictionary<uint, Node>  _nodes = new();
            private readonly Dictionary<NetId, uint> _last  = new();

            public int Count => _nodes.Count;

            public void Add(uint index, NetId root)
            {
                Remove(index);
                uint next = _last.TryGetValue(root, out uint last) ? last : None;
                if (next != None)
                    SetPrev(next, index);
                _nodes[index] = new Node { Root = root, Prev = None, Next = next };
                _last[root]   = index;
            }

            public void Remove(uint index)
            {
                if (!_nodes.TryGetValue(index, out Node n))
                    return;
                _nodes.Remove(index);
                if (n.Next != None)
                    SetPrev(n.Next, n.Prev);
                if (n.Prev != None)
                    SetNext(n.Prev, n.Next);
                else if (n.Next != None)
                    _last[n.Root] = n.Next;
                else
                    _last.Remove(n.Root);
            }

            public List<uint> Take(NetId root)
            {
                if (!_last.Remove(root, out uint at))
                    return null;
                var into = new List<uint>();
                for (; at != None; at = _nodes[at].Next)
                    into.Add(at);
                for (int i = 0; i < into.Count; i++)
                    _nodes.Remove(into[i]);
                into.Reverse();
                return into;
            }

            public void Clear()
            {
                _nodes.Clear();
                _last.Clear();
            }

            private void SetPrev(uint index, uint prev)
            {
                Node n = _nodes[index];
                n.Prev        = prev;
                _nodes[index] = n;
            }

            private void SetNext(uint index, uint next)
            {
                Node n = _nodes[index];
                n.Next        = next;
                _nodes[index] = n;
            }
        }

        private unsafe void BindNestedLocal(NetworkObject root, NetworkPlayerId inputOwner)
        {
            NetworkObject[] nested = root.GatherNested();
            if (nested.Length == 0)
                return;
            int   group = World.Group(root.Entity);
            NetId id    = root.NetId;
            for (int k = 0; k < nested.Length; k++)
            {
                NetworkObject child = nested[k];
                child.CacheBehaviours(_sb.IncludeInactiveObjects, NestedHeaderWords);
                NetickEntityId entity = CreateEntity(child, EntityTypes.Nested(root.PrefabTypeId, k), group);
                if (World.IsValidEntity(entity))
                    *(NetId*)EntityHeader(World, entity, NestedHeaderWords) = id;
                BindLocal(child, entity, false, 0, 0, inputOwner);
            }
        }

        private unsafe void BindOrParkNested(NetickEntityId entity, int type, bool hidden, bool deferred)
        {
            EntityTypes.IsNested(type, out int rootType, out int k);
            NetId* header = (NetId*)EntityHeader(World, entity, NestedHeaderWords);
            NetId  rootId = header == null ? default : *header;
            if (!FindObject(rootId, out NetworkObject root) || !root.Alive || root.Retiring)
            {
                ForgetUnbound(entity.Index);
                _unbound[entity.Index] = new Unbound { Entity = entity, Type = type, Hidden = hidden, IsNested = true };
                _nestedWaiting.Add(entity.Index, rootId);
                return;
            }

            NetworkObject[] nested = root.GatherNested();
            if (root.PrefabTypeId != rootType || k >= nested.Length)
            {
                _sb.LogError($"A nested object of prefab type {rootType} arrived for '{root.name}', which does not hold it. The peers disagree on the prefab.");
                return;
            }

            NetworkObject child = nested[k];
            if (child.Alive)
            {
                _sb.LogWarning($"'{child.name}' in '{root.name}' is already bound; a second nested entity for it is ignored.");
                return;
            }

            child.CacheBehaviours(_sb.IncludeInactiveObjects, NestedHeaderWords);
            if (World.StateBytes(entity) < child.TotalStateWords * 4)
                _sb.LogError($"Nested '{child.name}' holds {World.StateBytes(entity)} state bytes; it needs {child.TotalStateWords * 4} here. The peers disagree on its layout.");
            else
                BindProxyInstance(child, entity, Tick.Invalid, 0, hidden, deferred);
        }

        private void BindWaitingNested(NetworkObject root)
        {
            if (_nestedWaiting.Count == 0 || root.NestedRoot != null)
                return;
            List<uint> ready = _nestedWaiting.Take(root.NetId);
            if (ready == null)
                return;
            for (int i = 0; i < ready.Count; i++)
            {
                if (!_unbound.TryGetValue(ready[i], out Unbound u))
                    continue;
                ForgetUnbound(ready[i]);
                if (World.IsValidEntity(u.Entity))
                    BindOrParkNested(u.Entity, u.Type, u.Hidden, deferred: true);
            }
        }

        // A parentable is checked on bind and receive, and moved when its state names another parent; an interpolated proxy trails the change.
        // One whose parent is absent waits at home for its Id. A despawning object takes its own parts home, and sends home others under it.

        private readonly List<NetworkParentable>            _parentChecks    = new();
        private readonly List<NetworkParentable>            _parentRetry     = new();   // refused, as its parent was below it: checked next frame
        private readonly List<NetworkParentable>            _parentTrailing  = new();
        private readonly List<NetworkParentable>            _parentPredicted = new();
        private readonly Dictionary<int, NetworkParentable> _awaiting        = new();
        private static readonly List<NetworkParentable>     _belowParts      = new();
        private static readonly List<NetworkObject>         _belowObjects    = new();

        internal void QueueParentChecks(NetworkObject no)
        {
            NetworkParentable[] parts = no.Parentables;
            for (int i = 0; i < parts.Length; i++)
            {
                NetworkParentable p = parts[i];
                if (p.ParentQueued)
                    continue;
                if (p.ParentFound && !p.ParentDue.IsValid && p.AwaitedParent < 0 && p.StateEntry().SamePlace(p.Shown))
                    continue;
                p.ParentQueued = true;
                _parentChecks.Add(p);
            }
        }

        private void QueueParentCheck(NetworkParentable p)
        {
            if (p.ParentQueued)
                return;
            p.ParentQueued = true;
            _parentChecks.Add(p);
        }

        internal void ParentArrived(int id)
        {
            if (!_awaiting.Remove(id, out NetworkParentable p))
                return;
            while (p != null)
            {
                NetworkParentable next = p.NextAwaiting;
                p.NextAwaiting  = p.PrevAwaiting = null;
                p.AwaitedParent = -1;
                QueueParentCheck(p);
                p = next;
            }
        }

        private void AwaitParent(NetworkParentable p, int id)
        {
            (p.AwaitedParent, p.PrevAwaiting, p.NextAwaiting) = (id, null, _awaiting.TryGetValue(id, out NetworkParentable first) ? first : null);
            if (first != null)
                first.PrevAwaiting = p;
            _awaiting[id] = p;
        }

        private void StopAwaitingParent(NetworkParentable p)
        {
            if (p.AwaitedParent < 0)
                return;
            if (p.PrevAwaiting != null)
                p.PrevAwaiting.NextAwaiting = p.NextAwaiting;
            else if (p.NextAwaiting != null)
                _awaiting[p.AwaitedParent] = p.NextAwaiting;
            else
                _awaiting.Remove(p.AwaitedParent);
            if (p.NextAwaiting != null)
                p.NextAwaiting.PrevAwaiting = p.PrevAwaiting;
            p.PrevAwaiting  = p.NextAwaiting = null;
            p.AwaitedParent = -1;
        }

        internal void ForgetParent(NetworkObject no)
        {
            NetworkParentable[] parts = no.Parentables;
            for (int i = 0; i < parts.Length; i++)
            {
                NetworkParentable p = parts[i];
                p.ParentQueued = false;
                p.ParentDue    = Tick.Invalid;
                if (p.ParentTrailing)
                {
                    p.ParentTrailing = false;
                    int idx = _parentTrailing.IndexOf(p);
                    if (idx >= 0)
                        _parentTrailing.SwapRemoveAt(idx);
                }

                if (p.ParentPredicted)
                {
                    p.ParentPredicted = false;
                    int idx = _parentPredicted.IndexOf(p);
                    if (idx >= 0)
                        _parentPredicted.SwapRemoveAt(idx);
                }

                StopAwaitingParent(p);
            }
        }

        private void ClearParents()
        {
            foreach (NetworkParentable first in _awaiting.Values)
                for (NetworkParentable p = first, next; p != null; p = next)
                    (next, p.PrevAwaiting, p.NextAwaiting, p.AwaitedParent) = (p.NextAwaiting, null, null, -1);
            for (int i = 0; i < _parentTrailing.Count; i++)
                (_parentTrailing[i].ParentTrailing, _parentTrailing[i].ParentDue) = (false, Tick.Invalid);
            for (int i = 0; i < _parentPredicted.Count; i++)
                _parentPredicted[i].ParentPredicted = false;
            _awaiting.Clear();
            _parentChecks.Clear();
            _parentPredicted.Clear();
            _parentRetry.Clear();
            _parentTrailing.Clear();
        }

        private void ApplyParents()
        {
            for (int i = 0; i < _parentRetry.Count; i++)
                QueueParentCheck(_parentRetry[i]);
            _parentRetry.Clear();
            for (int i = 0; i < _parentChecks.Count; i++)
            {
                NetworkParentable p = _parentChecks[i];
                if (!p.ParentQueued)
                    continue;
                p.ParentQueued = false;
                ApplyParent(p);
            }

            _parentChecks.Clear();
        }

        /// <summary>After the play head moves: proxies trailing a parent change take their drawn state's parent, before interpolation.</summary>
        private void FollowDrawnParents()
        {
            for (int i = _parentTrailing.Count - 1; i >= 0; i--)
            {
                NetworkParentable p = _parentTrailing[i];
                if (p.ParentDue.IsValid)
                    ApplyParent(p);
                if (p.ParentDue.IsValid && p.Object is not null && p.Object.Alive)
                    continue;
                p.ParentTrailing = false;
                _parentTrailing.SwapRemoveAt(i);
            }
        }

        private unsafe ParentEntry ShownStateParent(NetworkParentable p)
        {
            NetworkObject no    = p.Object;
            ParentEntry   state = p.StateEntry();
            if (no.UsesLocalTimeline || Playback)
            {
                p.ParentDue = Tick.Invalid;
                return state;
            }

            if (!state.SamePlace(p.Shown) || p.ParentDue.IsValid)
                p.ParentDue = World.RecvTick(no.Entity);
            if (!p.ParentDue.IsValid)
                return state;
            if (!World.TryInterpolate(no.Entity, out NetickInterp it, NetickInterpSource.Remote) || it.To == IntPtr.Zero || it.ToTick >= p.ParentDue)
            {
                p.ParentDue = Tick.Invalid;
                return state;
            }

            if (!p.ParentTrailing)
            {
                p.ParentTrailing = true;
                _parentTrailing.Add(p);
            }

            return ParentEntry.Read((uint*)it.To + p.EntryWord);
        }

        internal bool ResolveParent(in ParentEntry e, out NetworkObject parent, out Transform target)
        {
            (parent, target) = (null, null);
            if (e.IsHome)
                return true;
            if (!FindObject(_sb.NetIdOf(e.Id, e.Generation), out NetworkObject found) || !found.Alive || found.Retiring)
                return false;
            NetworkBehaviour part = e.TargetIndex == 0 ? null : found.GetBehaviourById<NetworkBehaviour>(e.TargetIndex - 1);
            if (e.TargetIndex != 0 && part == null)
                return false;   // the peers' prefabs disagree, which the prefab fingerprint refuses
            (parent, target) = (found, part != null ? part.transform : found.transform);
            return true;
        }

        private void ApplyParent(NetworkParentable p, bool undo = false)
        {
            NetworkObject no = p.Object;
            if (no is null || !no.Alive || (no.CachedStateOwner && !p.ParentDue.IsValid))
                return;   // the state owner placed its own when it set it; one taken over while trailing catches up
            ParentEntry e       = ShownStateParent(p);
            bool        refused = false;
            if (!e.SamePlace(p.Shown) || !p.ParentFound)
            {
                bool found = ResolveParent(e, out NetworkObject parent, out Transform target);
                // State owners on two peers can each place theirs under the other's.
                refused = target != null && (target == p.transform || target.IsChildOf(p.transform));
                if (refused)
                    (parent, target) = (null, null);
                p.PlaceUnder(parent, target, e, found && !refused, undo ? p.Shown.Stays : e.Stays);
            }

            StopAwaitingParent(p);
            if (refused)
                _parentRetry.Add(p);
            else if (!p.ParentFound)
                AwaitParent(p, (int)e.Id);
        }

        internal void ParentPredicted(NetworkParentable p)
        {
            if (p.ParentPredicted)
                return;
            p.ParentPredicted = true;
            _parentPredicted.Add(p);
        }

        /// <summary>Rollback: predicted parentables go back under the server state's parent before their pose, so it lands there; only those
        /// reparented, received or queued can differ. Resimulation reparents them as the game does.</summary>
        private void RestorePredictedParents()
        {
            for (int i = 0; i < _parentPredicted.Count; i++)
            {
                _parentPredicted[i].ParentPredicted = false;
                RestorePredictedParent(_parentPredicted[i]);
            }

            _parentPredicted.Clear();
            // A received one is placed now: the resimulation places what it sets, so the frame end has nothing left to check.
            for (int i = 0; i < _parentChecks.Count; i++)
                if (_parentChecks[i].ParentQueued && RestorePredictedParent(_parentChecks[i]))
                    _parentChecks[i].ParentQueued = false;
            for (int i = 0, n = _parentRetry.Count; i < n; i++)
                RestorePredictedParent(_parentRetry[i]);
        }

        private bool RestorePredictedParent(NetworkParentable p)
        {
            NetworkObject no = p.Object;
            if (no is null || no.ResimIndex < 0 || no.Retiring)
                return false;
            ApplyParent(p, undo: true);
            return true;
        }

        /// <summary>Before a despawning object is pooled or destroyed: its own parts come home to leave with it, and others' parentables under
        /// it are sent home.</summary>
        private void ReleaseHeld(NetworkObject no)
        {
            if (!no)
                return;
            NetworkParentable[] own = no.Parentables;
            for (int i = 0; i < own.Length; i++)
                own[i].GoHome();
            if (no.transform.childCount == 0)
                return;
            no.GetComponentsInChildren(true, _belowParts);
            for (int i = 0; i < _belowParts.Count; i++)
            {
                NetworkParentable p     = _belowParts[i];
                NetworkObject     other = p.Object;
                if (p.EntryWord < 0 || other == null || other == no || !other.Alive || other.Sandbox != _sb || !p.transform.IsChildOf(no.transform))
                    continue;
                if (other.IsStateOwner && !other.Retiring)
                    p.SetParent(null);
                else
                    p.GoHome();
            }

            // Objects placed under it some other way leave for the scene.
            no.GetComponentsInChildren(true, _belowObjects);
            for (int i = 0; i < _belowObjects.Count; i++)
            {
                NetworkObject child = _belowObjects[i];
                if (child == no || !child.Alive || child.Sandbox != _sb || child.NestedRoot == no || !child.transform.IsChildOf(no.transform))
                    continue;
                child.transform.SetParent(null, true);
                _sb.PlaceInSandbox(child.gameObject);
            }

            _belowParts.Clear();
            _belowObjects.Clear();
        }
    }
}
