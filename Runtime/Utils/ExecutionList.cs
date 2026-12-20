using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Profiling;
using UnityEngine;

namespace Netick.Unity
{
    internal enum TickSet
    {
        All,            // every one listed
        Owned,          // objects this peer is the state owner of, and attached ones
        OwnedObjects,   // objects this peer is the state owner of
        Others,         // objects this peer is not the state owner of, and attached ones
    }

    internal sealed class ExecutionList
    {
        /// <summary>One behaviour type's behaviours. Chains run in the order their types declare ([ExecutionOrder],
        /// [ExecuteAfter], [ExecuteBefore]), then by full type name. A behaviour with no NetworkObject is one attached
        /// to the sandbox on its own: it has no state owner, and runs while its component is enabled.</summary>
        private sealed class Chain
        {
            public readonly Type           Type;
            public readonly int            Order;
            public readonly bool           Networked;
            public readonly int            Overrides;   // the callbacks its type overrides (Callbacks bits): only these are called
            public readonly BehaviourHooks Hooks;
            public NetickBehaviour[]       Items;
            public int                     Count;
            private bool                   _marked;
            private ProfilerMarker         _fixedUpdate, _update, _render;

            public Chain(NetworkSandbox sandbox, NetickBehaviour first)
            {
                Type      = first.GetType();
                Order     = ExecutionOrders.Of(first);
                Networked = first is NetworkBehaviour;
                Overrides = first.NetworkCallbacks;
                Hooks     = sandbox.HooksOf(Type);
                Items     = new NetickBehaviour[8];
            }

            public ProfilerMarker MarkerOf(int callback)
            {
                if (!_marked)
                {
                    _fixedUpdate = new ProfilerMarker(ProfilerCategory.Scripts, $"{Type.Name}.NetworkFixedUpdate");
                    _update      = new ProfilerMarker(ProfilerCategory.Scripts, $"{Type.Name}.NetworkUpdate");
                    _render      = new ProfilerMarker(ProfilerCategory.Scripts, $"{Type.Name}.NetworkRender");
                    _marked      = true;
                }

                if (callback == Callbacks.FixedUpdate)
                    return _fixedUpdate;
                if (callback == Callbacks.Update)
                    return _update;
                return _render;
            }

            public bool Calls(int callback) => (Overrides & callback) != 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Holds(NetickBehaviour b, int slot) => (uint)slot < (uint)Count && ReferenceEquals(Items[slot], b);
        }

        private readonly NetworkSandbox                      _sandbox;
        private readonly int                                 _list;
        private readonly List<Chain>                         _chains  = new(32);
        private readonly Dictionary<Type, Chain>             _byType  = new(32);
        private bool                                         _iterating;
        private readonly List<(NetickBehaviour b, bool add)> _pending = new(16);

        public ExecutionList(NetworkSandbox sandbox, int list) => (_sandbox, _list) = (sandbox, list);

        private Chain ChainFor(NetickBehaviour b)
        {
            Type t = b.GetType();
            if (_byType.TryGetValue(t, out var c))
                return c;
            c          = new Chain(_sandbox, b);
            _byType[t] = c;
            _chains.Add(c);
            // Order, then FullName — deterministic across peers (resimulation depends on it).
            _chains.Sort((a, b) =>
            {
                int cmp = a.Order.CompareTo(b.Order);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Type.FullName, b.Type.FullName);
            });
            return c;
        }

        public void Add(NetworkObject o)
        {
            var bs = o.NetworkedBehaviours;
            for (int i = 0; i < bs.Length; i++)
                Add(bs[i]);
            var scripts = o.Scripts;
            for (int i = 0; i < scripts.Length; i++)
                Add(scripts[i]);
        }

        public void Remove(NetworkObject o)
        {
            var bs = o.NetworkedBehaviours;
            for (int i = 0; i < bs.Length; i++)
                Remove(bs[i]);
            var scripts = o.Scripts;
            for (int i = 0; i < scripts.Length; i++)
                Remove(scripts[i]);
        }

        public void Add(NetickBehaviour b)
        {
            if (_iterating)
            {
                _pending.Add((b, true));
                return;
            }

            var     c    = ChainFor(b);
            ref int slot = ref b.ExecSlot(_list);
            if (c.Holds(b, slot))
                return;
            if (c.Count == c.Items.Length)
                Array.Resize(ref c.Items, c.Count * 2);
            c.Items[c.Count] = b;
            slot             = c.Count++;
        }

        public void Remove(NetickBehaviour b)
        {
            if (_iterating)
            {
                _pending.Add((b, false));
                return;
            }

            int i = b.ExecSlot(_list);
            if (i < 0 || !_byType.TryGetValue(b.GetType(), out Chain c) || !c.Holds(b, i))
                return;
            var moved = c.Items[--c.Count];
            c.Items[i]            = moved;
            moved.ExecSlot(_list) = i;
            c.Items[c.Count]      = null;
            b.ExecSlot(_list)     = -1;
        }

        private void FlushPending()
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].add)
                    Add(_pending[i].b);
                else
                    Remove(_pending[i].b);
            }

            _pending.Clear();
        }

        public void Clear()
        {
            for (int c = 0; c < _chains.Count; c++)
            {
                var items = _chains[c].Items;
                for (int i = 0; i < _chains[c].Count; i++)
                    if (items[i] is not null)
                        items[i].ExecSlot(_list) = -1;
                Array.Clear(items, 0, _chains[c].Count);
                _chains[c].Count = 0;
            }

            _pending.Clear();
        }

        private static bool Runs(NetickBehaviour b)
        {
            NetworkObject o = b.Object;
            return o is null ? b != null && b.isActiveAndEnabled : o.Alive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Ticks(NetickBehaviour b, TickSet set, bool rerun)
        {
            NetworkObject o = b.Object;
            return o is null ? set != TickSet.OwnedObjects && b != null && b.isActiveAndEnabled && (!rerun || b.Resimulates)
                             : o.Alive && (set == TickSet.All || (set == TickSet.Others) != o.CachedStateOwner);
        }

        // Only a chain the game hooks counts its behaviours first: its hooks are told how many take part, and skipped
        // when none does. A chain's profiler marker begins before its hooks, or else at the first behaviour that runs.

        private static int CountTicks(Chain chain, TickSet set, bool rerun)
        {
            int count = 0;
            for (int i = 0; i < chain.Count; i++)
                if (Ticks(chain.Items[i], set, rerun))
                    count++;
            return count;
        }

        private static int CountRuns(Chain chain)
        {
            int count = 0;
            for (int i = 0; i < chain.Count; i++)
                if (Runs(chain.Items[i]))
                    count++;
            return count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Begin(Chain chain, int callback)
        {
            chain.MarkerOf(callback).Begin();
            return true;
        }

        private bool Enter(Chain chain, int callback, bool mark, Action<BehaviourCallbackContext> before, int count)
        {
            if (mark)
                Begin(chain, callback);
            Raise(before, count);
            return mark;
        }

        private void Leave(Chain chain, int callback, bool marked, Action<BehaviourCallbackContext> after, int count)
        {
            Raise(after, count);
            if (marked)
                chain.MarkerOf(callback).End();
        }

        private void Raise(Action<BehaviourCallbackContext> hook, int count)
        {
            if (hook == null)
                return;
            try
            {
                hook(new BehaviourCallbackContext(_sandbox, count));
            }
            catch (Exception e)
            {
                _sandbox.LogException(e);
            }
        }

        /// <summary>NetworkFixedUpdate over the behaviours <paramref name="set"/> picks. A behaviour on its own runs
        /// on every tick; with <paramref name="rerun"/> (a tick that ran before) only if it asked to be resimulated.</summary>
        public void FixedUpdate(TickSet set, bool rerun = false)
        {
            bool profiling = _sandbox.Monitor.IsTiming;
            _iterating = true;
            try
            {
                for (int ci = 0; ci < _chains.Count; ci++)
                {
                    Chain chain = _chains[ci];
                    if (chain.Count == 0)
                        continue;
                    Action<BehaviourCallbackContext> before = chain.Hooks.BeforeFixedUpdate, after = chain.Hooks.AfterFixedUpdate;
                    bool calls = chain.Calls(Callbacks.FixedUpdate), hooked = before != null || after != null;
                    if (!calls && !hooked)
                        continue;
                    int count = hooked ? CountTicks(chain, set, rerun) : 0;
                    if (hooked && count == 0)
                        continue;
                    bool marked = Enter(chain, Callbacks.FixedUpdate, profiling && hooked, before, count);
                    var  items  = chain.Items;
                    int  n      = calls ? chain.Count : 0;
                    for (int i = 0; i < n && i < chain.Count; i++)
                    {
                        var b = items[i];
                        if (b is null || !Ticks(b, set, rerun))
                            continue;
                        if (profiling && !marked)
                            marked = Begin(chain, Callbacks.FixedUpdate);
                        try
                        {
                            b.NetworkFixedUpdate();
                        }
                        catch (Exception e)
                        {
                            NetworkSandbox.LogBehaviourException(e, b);
                        }
                    }

                    Leave(chain, Callbacks.FixedUpdate, marked, after, count);
                }
            }
            finally
            {
                _iterating = false;
                FlushPending();
            }
        }

        public void Capture(bool ownedOnly)
        {
            _iterating = true;
            try
            {
                for (int ci = 0; ci < _chains.Count; ci++)
                {
                    Chain chain = _chains[ci];
                    if (chain.Count == 0 || !chain.Networked || !chain.Calls(Callbacks.GameEngineIntoNetcode))
                        continue;
                    var items = chain.Items;
                    int n     = chain.Count;
                    for (int i = 0; i < n && i < chain.Count; i++)
                    {
                        var b = (NetworkBehaviour)items[i];
                        if (b is null || !b.Object.Alive)
                            continue;
                        if (ownedOnly && !b.Object.CachedStateOwner)
                            continue;
                        try
                        {
                            b.GameEngineIntoNetcode();
                        }
                        catch (Exception e)
                        {
                            NetworkSandbox.LogBehaviourException(e, b);
                        }
                    }
                }
            }
            finally
            {
                _iterating = false;
                FlushPending();
            }
        }

        public void Update()
        {
            bool profiling = _sandbox.Monitor.IsTiming;
            _iterating = true;
            try
            {
                for (int ci = 0; ci < _chains.Count; ci++)
                {
                    Chain chain = _chains[ci];
                    if (chain.Count == 0)
                        continue;
                    Action<BehaviourCallbackContext> before = chain.Hooks.BeforeUpdate, after = chain.Hooks.AfterUpdate;
                    bool calls = chain.Calls(Callbacks.Update), hooked = before != null || after != null;
                    if (!calls && !hooked)
                        continue;
                    int count = hooked ? CountRuns(chain) : 0;
                    if (hooked && count == 0)
                        continue;
                    bool marked = Enter(chain, Callbacks.Update, profiling && hooked, before, count);
                    var  items  = chain.Items;
                    int  n      = calls ? chain.Count : 0;
                    for (int i = 0; i < n && i < chain.Count; i++)
                    {
                        var b = items[i];
                        if (b is null || !Runs(b))
                            continue;
                        if (profiling && !marked)
                            marked = Begin(chain, Callbacks.Update);
                        try
                        {
                            b.NetworkUpdate();
                        }
                        catch (Exception e)
                        {
                            NetworkSandbox.LogBehaviourException(e, b);
                        }
                    }

                    Leave(chain, Callbacks.Update, marked, after, count);
                }
            }
            finally
            {
                _iterating = false;
                FlushPending();
            }
        }

        public void Render()
        {
            bool profiling = _sandbox.Monitor.IsTiming;
            _iterating = true;
            try
            {
                for (int ci = 0; ci < _chains.Count; ci++)
                {
                    Chain chain = _chains[ci];
                    if (chain.Count == 0)
                        continue;
                    Action<BehaviourCallbackContext> before = chain.Hooks.BeforeRender, after = chain.Hooks.AfterRender;
                    bool calls = chain.Calls(Callbacks.Render), hooked = before != null || after != null;
                    if (!calls && !hooked)
                        continue;
                    int count = hooked ? CountRuns(chain) : 0;
                    if (hooked && count == 0)
                        continue;
                    bool marked = Enter(chain, Callbacks.Render, profiling && hooked, before, count);
                    var  items  = chain.Items;
                    int  n      = calls ? chain.Count : 0;
                    for (int i = 0; i < n && i < chain.Count; i++)
                    {
                        var b = items[i];
                        if (b is null || !Runs(b))
                            continue;
                        if (profiling && !marked)
                            marked = Begin(chain, Callbacks.Render);
                        try
                        {
                            b.NetworkRender();
                        }
                        catch (Exception e)
                        {
                            NetworkSandbox.LogBehaviourException(e, b);
                        }
                    }

                    Leave(chain, Callbacks.Render, marked, after, count);
                }
            }
            finally
            {
                _iterating = false;
                FlushPending();
            }
        }
    }
}
