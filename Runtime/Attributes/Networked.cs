using System;

namespace Netick.Unity
{
    /// <summary>Marks an auto-property on a <see cref="NetworkBehaviour"/> as networked
    /// state. Must be an auto-property (`{ get; set; }`) of a blittable value type.
    ///
    /// <para><paramref name="precision"/> quantizes float-based types (float, Vector2/3/4,
    /// Quaternion, Color, Angle): the value is stored as an int = round(value / precision), which
    /// delta/varint-compresses far better on the wire than a raw float. Default 0.001
    /// (~1mm for positions). Pass 0 (or negative) to store the float raw (no quantization).
    /// Ignored for integer types (always raw). Applies to collection elements and keys as well. A
    /// quantized Quaternion is stored as a rotation: it reads back with unit length, as the value
    /// written or its negation (the same rotation).</para>
    ///
    /// <para><paramref name="relevancy"/> picks the peers the property replicates to; see <see cref="Netick.Unity.Relevancy"/>.
    /// A peer it does not replicate to keeps the last value it received, the default if none.</para>
    ///
    /// <para><paramref name="capacity"/> declares a collection. The property is get-only and its type
    /// is a network collection view; it returns a view over state reserved for that many elements:
    /// <code>
    /// [Networked(capacity: 16)] public NetworkUnorderedList&lt;int&gt; Items { get; }
    /// [Networked(capacity: 4)]  public NetworkArray&lt;int&gt; Ammo { get; } = new NetworkArray&lt;int&gt;(4) { 30, 12 };
    /// </code>
    /// An array takes starting values, from an initializer or the inspector, and any collection spawns with
    /// what it was filled with before its object had state, in Awake for instance. A view read straight off
    /// the property cannot be assigned through its indexer (C# refuses, CS1612): use <c>Items.Set(i, v)</c>,
    /// or hold the view in a local. An [OnChanged] handler takes
    /// <c>OnChangedData&lt;NetworkUnorderedList&lt;int&gt;&gt;</c>, whose Previous and Current are read-only views
    /// valid only inside the handler.</para>
    ///
    /// <para>A <c>string</c> property holds up to 32 characters, or <paramref name="capacity"/>: 8, 16, 32, 64, 128 or 256. It is
    /// stored as the NetworkString of that capacity, and its [OnChanged] handler takes that type,
    /// <c>OnChangedData&lt;NetworkString32&gt;</c> by default. Reading it makes a string only when the text has changed.</para>
    ///
    /// <para>A property declared as a <see cref="NetworkObject"/> or a behaviour type holds a reference
    /// to it: each peer's getter returns its own instance, or null while that object is destroyed or
    /// not on that peer. Only an object spawned in the same sandbox can be assigned. An [OnChanged]
    /// handler takes <c>OnChangedData&lt;NetworkObjectRef&gt;</c> or
    /// <c>OnChangedData&lt;NetworkBehaviourRef&lt;T&gt;&gt;</c>. A struct or a collection holds those
    /// ref types instead.</para>
    ///
    /// <para>Inside a struct, <paramref name="capacity"/> declares an array held in the struct itself:
    /// <code>
    /// public struct Loadout
    /// {
    ///     public int Team;
    ///     [Networked(capacity: 6)] public Span&lt;int&gt; Slots => default;
    /// }
    /// </code>
    /// The weaver adds storage for the elements after the struct's own fields and makes the getter
    /// return a span over it. The struct stays a plain value, usable as a [Networked] property, an
    /// element, a key or an RPC argument. A span is over the variable it was read from:
    /// <c>behaviour.Gear.Slots[0] = 1</c> writes into a copy, so read the struct into a local, edit
    /// it and assign it back; and do not return a span of a local struct from its method.</para>
    ///
    /// <para>On an auto-property of a struct, an input struct for one, <paramref name="precision"/> quantizes the member as it does a
    /// behaviour's property: <c>[Networked] public Vector3 Movement { get; set; }</c>. The struct keeps its size, and its field holds
    /// the encoded value, which compresses better on the wire. A member of a type that is not quantized stays as it is.</para></summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class Networked : Attribute
    {
        public readonly float     Precision;
        public readonly Relevancy Relevancy;
        public readonly int       Capacity;
        public Networked(float precision = 0.001f, Relevancy relevancy = Relevancy.Everyone, int capacity = 0)
        {
            Precision = precision;
            Relevancy = relevancy;
            Capacity  = capacity;
        }
    }

    /// <summary>The peers a <see cref="Networked"/> property replicates to.</summary>
    public enum Relevancy
    {
        /// <summary>Every peer that has the object.</summary>
        Everyone   = 0,
        /// <summary>The object's input owner, and a peer a state-ownership grant names while it is pending. While the object's
        /// <see cref="NetworkObject.PredictionMode"/> is Everyone, every peer.</summary>
        InputOwner = 1,
        /// <summary>Only the state owner. A peer receives the values as it takes state ownership, and host-migration snapshots carry
        /// them to a new host. Peers predicting the object do not have them.</summary>
        StateOwner = 2,
    }

    /// <summary>Exclude a NetworkBehaviour from codegen (no [Networked] processing).</summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class IgnoreCodeGen : Attribute
    {
    }
}
