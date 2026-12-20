using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Netick.Unity
{
    internal static class NetickUtils
    {
        /// <summary>Remove the element at <paramref name="i"/> in O(1) by moving the last one into its place.
        /// Returns the element now at <paramref name="i"/> (the removed one when it was last), so a caller can
        /// store its index before clearing the removed one's.</summary>
        public static T SwapRemoveAt<T>(this List<T> list, int i)
        {
            int last  = list.Count - 1;
            T   moved = list[last];
            list[i] = moved;
            list.RemoveAt(last);
            return moved;
        }

        /// <summary>One scratch list per element type, for a pass that fills and clears it before anything
        /// else can use it (main thread only).</summary>
        public static class Scratch<T>
        {
            public static readonly List<T> List = new();
        }

        /// <summary>Compares by reference: a destroyed Unity object stays its own key.</summary>
        public sealed class ByReference<T> : IEqualityComparer<T> where T : class
        {
            public static readonly ByReference<T> Comparer = new ByReference<T>();

            public bool Equals(T a, T b) => ReferenceEquals(a, b);
            public int  GetHashCode(T o) => RuntimeHelpers.GetHashCode(o);
        }

        // .NET Standard 2.1 has no BitOperations.

        private static readonly byte[] TrailingZeroTable =
        {
            0,  1,  48, 2,  57, 49, 28, 3,  61, 58, 50, 42, 38, 29, 17, 4,
            62, 55, 59, 36, 53, 51, 43, 22, 45, 39, 33, 30, 24, 18, 12, 5,
            63, 47, 56, 27, 60, 41, 37, 16, 54, 35, 52, 21, 44, 32, 23, 11,
            46, 26, 40, 15, 34, 20, 31, 10, 25, 14, 19, 9,  13, 8,  7,  6,
        };

        /// <summary>The index of the lowest set bit. <paramref name="v"/> must not be 0.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int TrailingZeros(ulong v) => TrailingZeroTable[((v & (0UL - v)) * 0x03F79D71B4CB0A89UL) >> 58];

        // Hierarchy walks: depth first, in hierarchy order, so every peer visits alike.

        public static void OwnComponents<T>(Transform t, List<T> into)
        {
            List<T> node = Scratch<T>.List;
            t.GetComponents(node);
            into.AddRange(node);
            node.Clear();
            for (int i = 0; i < t.childCount; i++)
            {
                Transform c = t.GetChild(i);
                if (!c.TryGetComponent(out NetworkObject _))
                    OwnComponents(c, into);
            }
        }

        public static bool InactiveBelow(Transform t, Transform root)
        {
            for (; t != null && t != root; t = t.parent)
                if (!t.gameObject.activeSelf)
                    return true;
            return false;
        }

        public static void CollectTagged(Transform t, string tag, List<GameObject> results, bool includeInactive)
        {
            if (!includeInactive && !t.gameObject.activeInHierarchy)
                return;
            if (t.CompareTag(tag))
                results.Add(t.gameObject);
            for (int i = 0; i < t.childCount; i++)
                CollectTagged(t.GetChild(i), tag, results, includeInactive);
        }

        public static GameObject FindTagged(Transform t, string tag, bool includeInactive)
        {
            if (!includeInactive && !t.gameObject.activeInHierarchy)
                return null;
            if (t.CompareTag(tag))
                return t.gameObject;
            for (int i = 0; i < t.childCount; i++)
            {
                GameObject found = FindTagged(t.GetChild(i), tag, includeInactive);
                if (found != null)
                    return found;
            }

            return null;
        }

        // A rigidbody's velocity under its Unity 6 name and the name before it.

        public static Vector3 LinearVelocity(this Rigidbody body)
        {
#if UNITY_6000_0_OR_NEWER
            return body.linearVelocity;
#else
            return body.velocity;
#endif
        }

        public static void SetLinearVelocity(this Rigidbody body, Vector3 velocity)
        {
#if UNITY_6000_0_OR_NEWER
            body.linearVelocity = velocity;
#else
            body.velocity = velocity;
#endif
        }

        public static Vector2 LinearVelocity(this Rigidbody2D body)
        {
#if UNITY_6000_0_OR_NEWER
            return body.linearVelocity;
#else
            return body.velocity;
#endif
        }

        public static void SetLinearVelocity(this Rigidbody2D body, Vector2 velocity)
        {
#if UNITY_6000_0_OR_NEWER
            body.linearVelocity = velocity;
#else
            body.velocity = velocity;
#endif
        }

        /// <summary>The entity types Netick.Unity reserves beside the prefab types (1..N). Peers agree on each without
        /// registering it, so none may move.</summary>
        public static class EntityTypes
        {
            //   1_000_001 .. 1_000_005   one entity each: scene state, scene object, membership, presence, sandbox object
            //   1_100_000 + 19 bits      input rings: a hash of the input struct's full name
            //   1 << 21 + 21 bits        prefabs registered by key: a hash of the key and the layout
            //   1_000_000_000 + ...      nested objects: root prefab type * MaxNested + index

            public const int SceneState    = 1_000_001;
            public const int SceneObject   = 1_000_002;
            public const int Membership    = 1_000_003;
            public const int Presence      = 1_000_004;
            public const int SandboxObject = 1_000_005;

            // Input rings: a type only one build has changes nothing.

            private const int InputBase = 1_100_000;
            private const int InputMask = 0x7FFFF;

            private static readonly Dictionary<int, Type> _inputs = new();
            private static int[]                          _allInputs;
            private static string                         _clash;

            static EntityTypes() => AddInput(typeof(RewindInput));

            public static bool IsInput(int type) => type >= InputBase && type <= InputBase + InputMask;

            public static int InputOf(Type t)
            {
                uint h = Fnv1a.Hash32(t.FullName);
                return InputBase + (int)((h ^ (h >> 19)) & InputMask);
            }

            public static class Input<T> where T : unmanaged, INetworkInput
            {
                public static readonly int Id = InputOf(typeof(T));
            }

            public static void AddInput(Type t)
            {
                int id = InputOf(t);
                if (_inputs.TryGetValue(id, out Type other) && other != t)
                    _clash = $"Input types {other.FullName} and {t.FullName} share a stream id; rename one of them.";
                else
                    _inputs[id] = t;
                _allInputs = null;
            }

            public static int[] AllInputs
            {
                get
                {
                    if (_clash != null)
                        throw new InvalidOperationException(_clash);
                    if (_allInputs == null)
                    {
                        _allInputs = new int[_inputs.Count];
                        _inputs.Keys.CopyTo(_allInputs, 0);
                    }

                    return _allInputs;
                }
            }

            public static int[] InputStrides(int localPlayers)
            {
                int[] types = (int[])AllInputs.Clone();
                Array.Sort(types);
                var pairs = new int[types.Length * 2];
                int n     = 0;
                foreach (int type in types)
                {
                    int stride = NetickWorld.InputStateStride(UnsafeUtility.SizeOf(_inputs[type]), localPlayers);
                    if (stride <= 0)
                        continue;
                    pairs[n++] = type;
                    pairs[n++] = stride;
                }

                return n == pairs.Length ? pairs : pairs.AsSpan(0, n).ToArray();
            }

            private const int KeyedBase = 1 << 21;   // and as many: the types of their nested objects still fit

            /// <summary>Peers whose copies of the prefab differ get different types.</summary>
            public static int Keyed(string key, NetworkObject prefab, bool includeInactive = false)
            {
                ulong h = Fnv1a.Hash64(NetworkSandbox.PrefabFingerprint(new[] { prefab }, includeInactive), Fnv1a.Hash64(key));
                return KeyedBase + (int)((h ^ (h >> 21) ^ (h >> 42)) & (KeyedBase - 1));
            }

            public const int NestedBase = 1_000_000_000;
            public const int MaxNested  = 256;

            public static int Nested(int rootType, int index) => NestedBase + rootType * MaxNested + index;

            public static bool IsNested(int type, out int rootType, out int index)
            {
                rootType = index = 0;
                if (type < NestedBase)
                    return false;
                int rel = type - NestedBase;
                rootType = rel / MaxNested;
                index    = rel % MaxNested;
                return true;
            }
        }
    }
}
