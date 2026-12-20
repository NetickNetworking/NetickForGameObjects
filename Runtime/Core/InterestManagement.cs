using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    /// <summary>How a <see cref="NetworkObject"/> chooses who receives it.</summary>
    public enum BroadPhaseFilter
    {
        /// <summary>Everyone.</summary>
        Global,
        /// <summary>The peers whose areas overlap the cell it is in.</summary>
        AreaOfInterest,
        /// <summary>The peers interested in its <see cref="NetworkObject.InterestGroup"/>.</summary>
        Custom,
    }

    /// <summary>A sandbox's interest management: which objects sync to each peer. An object's broad phase filter puts
    /// it in an interest group: everyone's, a custom group the peers subscribed to it receive
    /// (<see cref="NetworkSandbox.SetGroupInterest"/>), or, with area of interest on, the group of the cell it is in, which
    /// a peer receives while its areas overlap the cell. With per-peer rates on, an object can also sync to one peer
    /// less often, or not at all (<see cref="NetworkObject.SetSyncDivisor"/>). Call it on the peer that syncs them:
    /// the server, or each peer of a mesh for its own objects.
    ///
    /// <para>The cells of AoI World Size repeat past it, so the world has no bounds: a cell out there shares a group
    /// with one inside, which can only give a peer something it did not need, never withhold something it did. An
    /// object can also sync to a peer less often the farther it is from that peer's areas.</para></summary>
    public sealed class InterestManagement
    {
        private struct Area
        {
            public int        Layer, Slot;
            public Bounds     Bounds;
            public Transform  Follow;       // null for an area that stays put
            public Vector3Int Min, Max;
        }

        private struct Layer
        {
            public int FirstWord, Words;
        }

        private const int  RatePairsPerTick = 2048;
        private const long MaxCells         = 1 << 20;

        private readonly NetworkSandbox      _sb;
        private readonly InterestGrid        _grid;
        private readonly float               _fullRateDistance;
        private readonly int                 _maxDivisor;
        private readonly int                 _words, _maxPeers;
        private readonly Layer[]             _layers;
        private readonly List<Area>[]        _areas;
        private readonly List<uint>          _peers     = new();
        private readonly int[]               _peerAt;              // per peer: its place in _peers; -1 = none
        private readonly List<NetworkObject> _objects   = new();
        private readonly ulong[]             _have;
        private readonly ulong[]             _want;
        private readonly bool[]              _dirty;
        private readonly List<int>           _dirtyKeys = new();
        private NetickEntityId[]             _entities  = new NetickEntityId[64];
        private int                          _rateObject;
        private bool                         _warned;

        /// <summary>Area of interest is on for this sandbox: it has cells, and peers have areas.</summary>
        public bool AreaOfInterestEnabled => Layers > 0;

        /// <summary>Per-peer rates and hiding are on for this sandbox.</summary>
        public bool PerPeerRates { get; }

        internal InterestGrid Grid => _grid;

        public int Layers { get; }

        /// <summary>The custom interest groups there are, numbered from 0.</summary>
        public int CustomGroupCount { get; }

        internal InterestManagement(NetworkSandbox sandbox, NetickConfig settings, int maxPeers)
        {
            _sb              = sandbox;
            _maxPeers        = Math.Max(1, maxPeers);
            CustomGroupCount = Math.Max(0, settings.CustomInterestGroupCount);
            if (sandbox.IsReplaySandbox)
                return;
            _grid             = settings.MakeInterestGrid();
            _fullRateDistance = settings.FullRateDistance;
            _maxDivisor       = Mathf.Clamp(settings.MaxDivisor, 1, 255);
            PerPeerRates      = settings.UsesPerPeerRates;
            Layers            = _grid.Layers;
            if (Layers == 0)
                return;
            _layers = new Layer[Layers];
            for (int l = 0; l < Layers; l++)
            {
                long cells = _grid.CellCount(l);
                if (cells > MaxCells)
                    throw new ArgumentException($"Interest layer {l} has {cells} cells: use bigger cells or a smaller AoI World Size.", nameof(settings));
                int words = (int)(cells + 63) / 64;
                _layers[l] = new Layer { FirstWord = _words, Words = words };
                _words     += words;
            }

            _have   = new ulong[_maxPeers * _words];
            _want   = new ulong[_words];
            _dirty  = new bool[_maxPeers * Layers];
            _areas  = new List<Area>[_maxPeers];
            _peerAt = new int[_maxPeers];
            Array.Fill(_peerAt, -1);
        }

        /// <summary>Where a custom group is among the world's groups: after the one everyone receives, and before the cells.</summary>
        internal int CustomGroup(int group)
        {
            if ((uint)group >= (uint)CustomGroupCount)
                throw new ArgumentOutOfRangeException(nameof(group), group, $"There are {CustomGroupCount} custom interest groups (CustomInterestGroupCount), numbered from 0.");
            return 1 + group;
        }

        internal int GroupOf(Vector3 position, int layer = 0) => _grid.GroupOfCell(_grid.CellOf(position, layer), layer);

        /// <summary>The objects in a custom interest group that this peer syncs: those it is the state owner of and those it
        /// passes on for other members. They replace what <paramref name="results"/> holds.</summary>
        public void GetObjectsInGroup(int group, List<NetworkObject> results) => ObjectsOf(CustomGroup(group), results);

        /// <summary>The objects in a cell that this peer syncs: those it is the state owner of and those it passes on for
        /// other members. They replace what <paramref name="results"/> holds. A cell outside the world size shares its objects with the
        /// cell inside that it repeats.</summary>
        public void GetObjectsInCell(Vector3Int cell, List<NetworkObject> results, int layer = 0)
        {
            Check(layer);
            ObjectsOf(_grid.GroupOfCell(cell, layer), results);
        }

        private void ObjectsOf(int group, List<NetworkObject> results)
        {
            results.Clear();
            if (!_sb.HasWorld)
                return;
            int count = _sb.World.GroupEntities(group, _entities);
            if (count > _entities.Length)
            {
                _entities = new NetickEntityId[Math.Max(count, _entities.Length * 2)];
                count     = _sb.World.GroupEntities(group, _entities);
            }

            for (int i = 0; i < count; i++)
                if (_sb.Sim.TryGetBound(_entities[i], out NetworkObject no) && no.Alive)
                    results.Add(no);
        }

        /// <summary>The cell a position is in; an axis with no cell size is 0.</summary>
        public Vector3Int CellOf(Vector3 position, int layer = 0)
        {
            Check(layer);
            return _grid.CellOf(position, layer);
        }

        /// <summary>The space a cell covers. An axis with no cell size has none: the cell spans it whole.</summary>
        public Bounds CellBounds(Vector3Int cell, int layer = 0)
        {
            Check(layer);
            return _grid.CellBounds(cell, layer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Check(int layer)
        {
            if ((uint)layer >= (uint)Layers)
                throw new ArgumentOutOfRangeException(nameof(layer));
        }

        private static int Find(List<Area> areas, int layer, int slot)
        {
            for (int i = 0; areas != null && i < areas.Count; i++)
                if (areas[i].Layer == layer && areas[i].Slot == slot)
                    return i;
            return -1;
        }

        private void MarkDirty(uint peer, int layer)
        {
            int key = (int)peer * Layers + layer;
            if (_dirty[key])
                return;
            _dirty[key] = true;
            _dirtyKeys.Add(key);
        }

        private void Listed(uint peer, bool listed)
        {
            int at = _peerAt[peer];
            if (listed == at >= 0)
                return;
            if (listed)
            {
                _peerAt[peer] = _peers.Count;
                _peers.Add(peer);
                return;
            }

            _peerAt[_peers.SwapRemoveAt(at)] = at;
            _peerAt[peer]                    = -1;
        }

        private bool Usable(uint peer, int layer)
        {
            if (Layers == 0)
            {
                if (!_warned)
                    _sb.LogWarning("Area of interest is off for this sandbox (Enable Area Of Interest in its Netick Config), so it has no areas.");
                _warned = true;
                return false;
            }

            if (peer >= (uint)_maxPeers)
                throw new ArgumentOutOfRangeException(nameof(peer));
            Check(layer);
            return true;
        }

        private void Put(uint peer, int layer, int slot, Bounds bounds, Transform follow)
        {
            if (!Usable(peer, layer))
                return;
            var        area  = new Area
            {
                Layer  = layer,
                Slot   = slot,
                Bounds = bounds,
                Follow = follow,
                Min    = _grid.CellOf(bounds.min, layer),
                Max    = _grid.CellOf(bounds.max, layer),
            };
            List<Area> areas = _areas[peer] ??= new List<Area>();
            int        i     = Find(areas, layer, slot);
            if (i < 0)
                areas.Add(area);
            else
                areas[i] = area;
            Listed(peer, true);
            MarkDirty(peer, layer);
        }

        /// <summary>The peer receives the cells this box overlaps, until the area is changed or cleared.
        /// A peer can have several areas on a layer, told apart by <paramref name="slot"/>; it receives
        /// their union.</summary>
        public void SetArea(NetworkPlayerId peer, Bounds area, int layer = 0, int slot = 0) => Put(peer.Native, layer, slot, area, null);

        /// <summary>Like <see cref="SetArea"/>, with the box kept centred on a transform: the peer's
        /// avatar or camera, usually.</summary>
        public void Follow(NetworkPlayerId peer, Transform target, Vector3 size, int layer = 0, int slot = 0)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            Put(peer.Native, layer, slot, new Bounds(target.position, size), target);
        }

        public void ClearArea(NetworkPlayerId peer, int layer = 0, int slot = 0) => ClearArea(peer.Native, layer, slot);

        /// <summary>Drop every area of a peer: it receives no cell.</summary>
        public void ClearAreas(NetworkPlayerId peer) => ClearAreas(peer.Native);

        private void ClearArea(uint peer, int layer, int slot)
        {
            List<Area> areas = Layers == 0 || peer >= (uint)_maxPeers ? null : _areas[peer];
            int        i     = Find(areas, layer, slot);
            if (i < 0)
                return;
            areas.SwapRemoveAt(i);
            Listed(peer, areas.Count > 0);
            MarkDirty(peer, layer);
        }

        private void ClearAreas(uint peer)
        {
            List<Area> areas = Layers == 0 || peer >= (uint)_maxPeers ? null : _areas[peer];
            if (areas == null)
                return;
            for (int i = 0; i < areas.Count; i++)
                MarkDirty(peer, areas[i].Layer);
            areas.Clear();
            Listed(peer, false);
        }

        internal void Forget(uint peer)
        {
            if (Layers == 0 || peer >= (uint)_maxPeers)
                return;
            _areas[peer]?.Clear();
            Listed(peer, false);
            Array.Clear(_have, (int)peer * _words, _words);
            Array.Clear(_dirty, (int)peer * Layers, Layers);
            ClearCachedDivisor(peer);
        }

        internal void Joined(uint peer)
        {
            if (Layers == 0 || peer >= (uint)_maxPeers)
                return;
            Array.Clear(_have, (int)peer * _words, _words);
            for (int layer = 0; layer < Layers; layer++)
                MarkDirty(peer, layer);
            ClearCachedDivisor(peer);
        }

        private void ClearCachedDivisor(uint peer)
        {
            for (int i = 0; i < _objects.Count; i++)
            {
                byte[] divisors = _objects[i].AreaDivisors;
                if (divisors != null && peer < (uint)divisors.Length)
                    divisors[peer] = 0;
            }
        }

        private void UpdateAreas()
        {
            for (int p = _peers.Count - 1; p >= 0; p--)
            {
                uint       peer  = _peers[p];
                List<Area> areas = _areas[peer];
                for (int i = areas.Count - 1; i >= 0; i--)
                {
                    Area a = areas[i];
                    if (a.Follow is null)
                        continue;
                    if (a.Follow == null)
                    {
                        MarkDirty(peer, a.Layer);
                        areas.SwapRemoveAt(i);
                        continue;
                    }

                    a.Bounds.center = a.Follow.position;
                    Vector3Int min = _grid.CellOf(a.Bounds.min, a.Layer), max = _grid.CellOf(a.Bounds.max, a.Layer);
                    if (min != a.Min || max != a.Max)
                        MarkDirty(peer, a.Layer);
                    a.Min    = min;
                    a.Max    = max;
                    areas[i] = a;
                }

                if (areas.Count == 0)
                    Listed(peer, false);
            }

            for (int k = 0; k < _dirtyKeys.Count; k++)
            {
                int key = _dirtyKeys[k];
                if (!_dirty[key])
                    continue;
                _dirty[key] = false;
                Apply((uint)(key / Layers), key % Layers);
            }

            _dirtyKeys.Clear();
        }

        private void Apply(uint peer, int layer)
        {
            Layer      l     = _layers[layer];
            Vector3Int cells = _grid.Cells(layer);
            Array.Clear(_want, 0, l.Words);
            List<Area> areas = _areas[peer];
            for (int i = 0; areas != null && i < areas.Count; i++)
            {
                Area a = areas[i];
                if (a.Layer != layer)
                    continue;
                // An area as long as the grid covers all of that axis' cells, once.
                int nx = (int)Math.Min((long)a.Max.x - a.Min.x + 1, cells.x);
                int ny = (int)Math.Min((long)a.Max.y - a.Min.y + 1, cells.y);
                int nz = (int)Math.Min((long)a.Max.z - a.Min.z + 1, cells.z);
                for (int x = 0; x < nx; x++)
                    for (int y = 0; y < ny; y++)
                        for (int z = 0; z < nz; z++)
                        {
                            int g = _grid.Slot(a.Min + new Vector3Int(x, y, z), layer);
                            _want[g >> 6] |= 1UL << (g & 63);
                        }
            }

            int at = (int)peer * _words + l.FirstWord, first = _grid.FirstGroup(layer);
            for (int w = 0; w < l.Words; w++)
            {
                ulong changed = _want[w] ^ _have[at + w];
                while (changed != 0)
                {
                    int   bit  = TrailingZeros(changed);
                    ulong mask = 1UL << bit;
                    changed &= ~mask;
                    _sb.SetWorldGroupInterest(NetworkPlayerId.FromNative(peer), first + w * 64 + bit, (_want[w] & mask) != 0);
                }

                _have[at + w] = _want[w];
            }
        }

        private int LayerOf(NetworkObject no) => Mathf.Clamp(no.AoILayer, 0, Layers - 1);

        internal int InitialGroup(NetworkObject no, Vector3 position)
        {
            int group = GroupFor(no, position);
            RecordInitialArea(no, position, group);
            return group;
        }

        internal int GroupFor(NetworkObject no, Vector3 position)
        {
            if (no.BroadPhaseFilter == BroadPhaseFilter.Global)
                return 0;
            if (no.BroadPhaseFilter == BroadPhaseFilter.Custom)
            {
                if ((uint)no.InterestGroup < (uint)CustomGroupCount)
                    return CustomGroup(no.InterestGroup);
                _sb.LogError($"'{no.name}' is in custom interest group {no.InterestGroup}, and there are {CustomGroupCount} (CustomInterestGroupCount), " +
                             "numbered from 0; it reaches everyone.", no);
                return 0;
            }

            if (Layers == 0)
            {
                if (!_warned)
                    _sb.LogWarning($"'{no.name}' has the AreaOfInterest filter, but area of interest is off for this sandbox; " +
                                     "it reaches everyone.", no);
                _warned = true;
                return 0;
            }

            return GroupOf(position, LayerOf(no));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void RecordInitialArea(NetworkObject no, Vector3 position, int group)
        {
            if (no.BroadPhaseFilter == BroadPhaseFilter.AreaOfInterest && Layers > 0)
                (no.AreaAt, no.AreaGroup) = (position, group);
        }

        internal void Moved(NetworkObject no, Vector3 position)
        {
            no.AreaAt = position;
            if (Layers == 0)
                return;
            int group = GroupOf(position, LayerOf(no));
            if (group == no.AreaGroup)
                return;
            no.AreaGroup = group;
            _sb.World.SetGroup(no.Entity, group);
            for (int i = 0; no.Nested != null && i < no.Nested.Length; i++)
            {
                NetworkObject nested = no.Nested[i];
                if (nested.Alive && nested.AreaSource is null && nested.BroadPhaseFilter != BroadPhaseFilter.Custom)
                    _sb.World.SetGroup(nested.Entity, group);
            }
        }

        internal void Track(NetworkObject no)
        {
            if (Layers == 0 || _fullRateDistance <= 0f || no.BroadPhaseFilter != BroadPhaseFilter.AreaOfInterest || no.AreaIndex >= 0)
                return;
            no.AreaIndex = _objects.Count;
            _objects.Add(no);
        }

        internal void Untrack(NetworkObject no)
        {
            no.ManualRates = false;
            if (no.AreaDivisors != null)
                Array.Clear(no.AreaDivisors, 0, no.AreaDivisors.Length);
            int i = no.AreaIndex;
            if (i < 0 || i >= _objects.Count || !ReferenceEquals(_objects[i], no))
                return;
            _objects.SwapRemoveAt(i).AreaIndex = i;
            no.AreaIndex                       = -1;
        }

        private void UpdateRates()
        {
            float full = _fullRateDistance;
            if (full <= 0f || _objects.Count == 0 || _peers.Count == 0)
                return;
            NetickWorld world = _sb.World;
            int budget = RatePairsPerTick, max = _maxDivisor;
            for (int visited = 0; visited < _objects.Count && budget > 0; visited++)
            {
                if (_rateObject >= _objects.Count)
                    _rateObject = 0;
                NetworkObject no = _objects[_rateObject++];
                if (no.ManualRates || !no.Alive || no.Retiring || !no.CachedStateOwner)
                    continue;
                Vector3 p        = no.AreaPosition;
                int     layer    = LayerOf(no);
                byte[]  divisors = no.AreaDivisors;
                if (divisors == null || divisors.Length < _maxPeers)
                    divisors = no.AreaDivisors = new byte[_maxPeers];
                for (int q = 0; q < _peers.Count; q++)
                {
                    uint       peer    = _peers[q];
                    List<Area> areas   = _areas[peer];
                    float      nearest = float.MaxValue;
                    bool       any     = false;
                    for (int k = 0; k < areas.Count; k++)
                        if (areas[k].Layer == layer)
                        {
                            any     = true;
                            nearest = Mathf.Min(nearest, (p - areas[k].Bounds.center).sqrMagnitude);
                        }

                    if (!any)
                        continue;
                    int   divisor = 1;
                    float reach   = full;
                    while (divisor < max && nearest > reach * reach)
                    {
                        divisor <<= 1;
                        reach   *= 2f;
                    }

                    byte target = (byte)Math.Min(divisor, max);
                    if (divisors[peer] != target)
                    {
                        divisors[peer] = target;
                        world.SetSyncDivisor(no.Entity, NetworkPlayerId.FromNative(peer), target);
                    }

                    budget--;
                }
            }
        }

        /// <summary>Once per tick, before the tick's state is synced.</summary>
        internal void Tick()
        {
            if (Layers == 0)
                return;
            UpdateAreas();
            UpdateRates();
        }

        internal void GetAreas(List<(uint peer, int layer, Bounds bounds)> into)
        {
            into.Clear();
            for (int q = 0; _areas != null && q < _peers.Count; q++)
            {
                List<Area> areas = _areas[_peers[q]];
                for (int i = 0; i < areas.Count; i++)
                    into.Add((_peers[q], areas[i].Layer, areas[i].Bounds));
            }
        }
    }
}
