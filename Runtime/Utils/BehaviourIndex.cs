using System;
using System.Collections.Generic;

namespace Netick.Unity
{
    internal sealed class BehaviourIndex
    {
        // A behaviour keeps its place in its group in IndexSlot; removal swaps the group's last one into the hole.
        // A query type (a base class or an interface too) maps to the groups it covers, worked out on its first
        // query and again after a new type joins.

        private sealed class Group
        {
            public readonly Type     Type;
            public NetickBehaviour[] Items = new NetickBehaviour[8];
            public int               Count;

            public Group(Type type) => Type = type;
        }

        private readonly Dictionary<Type, Group>   _byType   = new(32);
        private readonly List<Group>               _groups   = new(32);
        private readonly Dictionary<Type, Group[]> _covering = new(16);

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

        public void Collect<T>(List<T> into) where T : class
        {
            into.Clear();
            Group[] groups = Covering(typeof(T));
            for (int g = 0; g < groups.Length; g++)
            {
                Group group = groups[g];
                for (int i = 0; i < group.Count; i++)
                    if (group.Items[i].Object.Alive)
                        into.Add((T)(object)group.Items[i]);
            }
        }

        public T First<T>() where T : class
        {
            Group[] groups = Covering(typeof(T));
            for (int g = 0; g < groups.Length; g++)
            {
                Group group = groups[g];
                for (int i = 0; i < group.Count; i++)
                    if (group.Items[i].Object.Alive)
                        return (T)(object)group.Items[i];
            }

            return null;
        }

        private void Add(NetickBehaviour b)
        {
            Type t = b.GetType();
            if (!_byType.TryGetValue(t, out Group group))
            {
                group      = new Group(t);
                _byType[t] = group;
                _groups.Add(group);
                _covering.Clear();
            }
            else if ((uint)b.IndexSlot < (uint)group.Count && ReferenceEquals(group.Items[b.IndexSlot], b))
                return;   // listed: a slot left by an index since dropped is not trusted

            if (group.Count == group.Items.Length)
                Array.Resize(ref group.Items, group.Count * 2);
            group.Items[group.Count] = b;
            b.IndexSlot              = group.Count++;
        }

        private void Remove(NetickBehaviour b)
        {
            int at = b.IndexSlot;
            if (at < 0 || !_byType.TryGetValue(b.GetType(), out Group group) || at >= group.Count || !ReferenceEquals(group.Items[at], b))
                return;
            NetickBehaviour moved = group.Items[--group.Count];
            group.Items[at]          = moved;
            moved.IndexSlot          = at;
            group.Items[group.Count] = null;
            b.IndexSlot              = -1;
        }

        private Group[] Covering(Type t)
        {
            if (_covering.TryGetValue(t, out Group[] found))
                return found;
            int n = 0;
            for (int g = 0; g < _groups.Count; g++)
                if (t.IsAssignableFrom(_groups[g].Type))
                    n++;
            found = n == 0 ? Array.Empty<Group>() : new Group[n];
            n     = 0;
            for (int g = 0; g < _groups.Count; g++)
                if (t.IsAssignableFrom(_groups[g].Type))
                    found[n++] = _groups[g];
            _covering[t] = found;
            return found;
        }
    }
}
