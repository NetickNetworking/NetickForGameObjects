using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    /// <summary>A sandbox's objects, owned and proxies, by <see cref="NetworkObject.Id"/>. An object is in it from its
    /// spawn until it begins to be destroyed. A foreach over it allocates nothing.</summary>
    public sealed class NetworkObjectTable : IReadOnlyDictionary<int, NetworkObject>
    {
        private readonly Dictionary<int, NetworkObject> _map = new Dictionary<int, NetworkObject>();

        internal NetworkObjectTable() { }

        public int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _map.Count; }
        public NetworkObject this[int id] { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _map[id]; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsKey(int id)                        => _map.ContainsKey(id);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(int id, out NetworkObject obj) => _map.TryGetValue(id, out obj);

        public Dictionary<int, NetworkObject>.KeyCollection   Keys   => _map.Keys;
        public Dictionary<int, NetworkObject>.ValueCollection Values => _map.Values;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Dictionary<int, NetworkObject>.Enumerator GetEnumerator() => _map.GetEnumerator();

        IEnumerable<int> IReadOnlyDictionary<int, NetworkObject>.          Keys   => _map.Keys;
        IEnumerable<NetworkObject> IReadOnlyDictionary<int, NetworkObject>.Values => _map.Values;
        IEnumerator<KeyValuePair<int, NetworkObject>> IEnumerable<KeyValuePair<int, NetworkObject>>.GetEnumerator() => _map.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _map.GetEnumerator();

        // An id names one object at a time: a later object at a reused id replaces an earlier one
        // still finishing its destruction, whose removal then leaves the later one in place.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Add(NetworkObject obj) => _map[obj.Id] = obj;

        internal void Remove(NetworkObject obj)
        {
            if (_map.TryGetValue(obj.Id, out NetworkObject mapped) && ReferenceEquals(mapped, obj))
                _map.Remove(obj.Id);
        }

        internal void Clear() => _map.Clear();
    }
}
