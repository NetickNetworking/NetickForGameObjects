using System;
using System.Collections.Generic;

namespace Netick.Unity
{
    /// <summary>Which timeline a property's change is detected against.</summary>
    public enum OnChangedSource
    {
        /// <summary>Follow the timeline the object is drawn from: <see cref="Local"/> if this peer is its state owner or
        /// predicts it, <see cref="Remote"/> otherwise.</summary>
        Auto   = 0,
        /// <summary>Follow the remote interpolation timeline. <c>Current</c> is the exact value of a received tick, never a
        /// blend, reported when the drawn interpolation starts moving to that tick. Use it for a property only the state
        /// owner writes on an object this peer predicts. On an object this peer is the state owner of, it is the newest
        /// value.</summary>
        Remote = 1,
        /// <summary>Always live. Fires as soon as the value is in state, prediction included.</summary>
        Local  = 2,
    }

    /// <summary>Put this on the METHOD that should run when a [Networked] property changes, naming
    /// the property:
    /// <code>
    /// [Networked] public int Health { get; set; }
    ///
    /// [OnChanged(nameof(Health))]
    /// private void OnHealthChanged(OnChangedData&lt;int&gt; change) { ... }
    /// </code>
    /// The handler must be an instance method returning void and taking exactly
    /// <c>OnChangedData&lt;T&gt;</c> of the property's type. See <see cref="OnChangedSource"/> for
    /// which timeline the change is detected against.
    ///
    /// <para>On the method rather than the property because the SUBSCRIBER declares the
    /// subscription — and because a derived behaviour can then observe a base class's property
    /// without the base having pre-planned a handler for it.</para>
    ///
    /// <para>ONE handler per property (a second is a codegen error): change detection remembers one
    /// value per property and updates it as soon as a handler fires, so a second handler would
    /// compare against the updated value and silently never run. A handler may live
    /// on a base class; if that class is in another assembly than the derived one, the handler
    /// must not be private. Overriding a virtual handler works and is not a duplicate.</para>
    ///
    /// <para>A [Networked] string's handler takes the NetworkString of its capacity, <c>OnChangedData&lt;NetworkString32&gt;</c>
    /// by default.</para>
    ///
    /// <para>Handlers run in the render phase, when a value becomes visible, on state owners too, and at most once per
    /// property each frame.</para></summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class OnChangedAttribute : Attribute
    {
        public string          Property { get; }
        public OnChangedSource Source   { get; }

        public OnChangedAttribute(string property, OnChangedSource source = OnChangedSource.Auto)
        {
            Property = property;
            Source   = source;
        }
    }

    /// <summary>The change, typed. <see cref="Previous"/> is what the game was last shown (on an
    /// object's first callback, the value its prefab or scene gives the property), <see cref="Current"/>
    /// the value that fired the callback — read Current rather than the property, which may hold a
    /// DIFFERENT value (the simulation runs ahead of the remote interpolation timeline). For a collection property both
    /// are read-only views of the collection's type, valid only inside the handler.</summary>
    public unsafe readonly struct OnChangedData<T> where T : unmanaged
    {
        private readonly int* _prev;
        private readonly int* _cur;
        private readonly int  _q;    // inverse precision for a quantized property; 0 = raw words
        private readonly bool _catchingUp;

        /// <summary>Public because the trampoline that builds this is emitted into the USER's
        /// assembly. <paramref name="inversePrecision"/> = round(1 / precision) for a quantized
        /// float property, 0 for raw words.</summary>
        public OnChangedData(int* prev, int* cur, int inversePrecision, bool catchingUp)
        {
            _prev       = prev;
            _cur        = cur;
            _q          = inversePrecision;
            _catchingUp = catchingUp;
        }

        public T Previous => Read(_prev);
        public T Current  => Read(_cur);

        /// <summary>The value was already there before this peer could see it change: the first callbacks
        /// of an object that was in the game when this peer joined (in peer-to-peer, when it connected to
        /// the object's peer), the first after it comes back into this peer's interest, and those after
        /// a replay starts, seeks or returns to the live game. False where the value was written, and for
        /// an object that spawned after this peer joined.</summary>
        public bool IsCatchingUp => _catchingUp;

        private T Read(int* p)
        {
            if (_q == 0)
                return *(T*)p;
            T      r = default;
            float* f = (float*)&r;
            if (typeof(T) == typeof(UnityEngine.Quaternion))
            {
                Quantization.ReadRotation(p, _q, f);
                return r;
            }

            float inv = 1f / _q;
            for (int i = 0, n = sizeof(T) / 4; i < n; i++)
                f[i] = p[i] * inv;
            return r;
        }
    }

    /// <summary>Which elements of a collection a change touched. Allocation-free: pass your own list.</summary>
    public static class OnChangedCollections
    {
        /// <summary>The indexes whose element differs between Previous and Current.</summary>
        public static void GetChangedIndexes<T>(this OnChangedData<NetworkArray<T>> change, List<int> indexes) where T : unmanaged
        {
            indexes.Clear();
            NetworkArray<T> previous = change.Previous, current = change.Current;
            for (int i = 0; i < current.Length; i++)
                if (!Same(previous[i], current[i]))
                    indexes.Add(i);
        }

        /// <summary>The indexes whose element differs between Previous and Current, including every
        /// index present in only one of them.</summary>
        public static void GetChangedIndexes<T>(this OnChangedData<NetworkUnorderedList<T>> change, List<int> indexes) where T : unmanaged
        {
            indexes.Clear();
            NetworkUnorderedList<T> previous = change.Previous, current = change.Current;
            int both = Math.Min(previous.Count, current.Count);
            for (int i = 0, n = Math.Max(previous.Count, current.Count); i < n; i++)
                if (i >= both || !Same(previous[i], current[i]))
                    indexes.Add(i);
        }

        private static unsafe bool Same<T>(T a, T b) where T : unmanaged => MemoryAllocation.Equal(&a, &b, sizeof(T));
    }

    /// <summary>Non-generic bridge to a typed callback: codegen emits one per property, building
    /// the OnChangedData&lt;T&gt; and calling the user method. Keeps the dispatch table uniform —
    /// a generic struct would need a generic delegate, which can't share one array.</summary>
    public unsafe delegate void OnChangedInvoker(NetworkBehaviour behaviour, int* previous, int* current, bool catchingUp);

    /// <summary>One tracked property in a behaviour's dispatch table. Offsets are LOCAL to the
    /// behaviour's slice for the property's relevancy.</summary>
    public readonly struct OnChangedEntry
    {
        public readonly int              LocalWord;
        public readonly int              Words;
        public readonly OnChangedSource  Source;
        public readonly OnChangedInvoker Invoke;
        public readonly Relevancy        Relevancy;

        public OnChangedEntry(int localWord, int words, OnChangedSource source, OnChangedInvoker invoke, Relevancy relevancy = Relevancy.Everyone)
        {
            LocalWord = localWord;
            Words     = words;
            Source    = source;
            Invoke    = invoke;
            Relevancy = relevancy;
        }
    }
}
