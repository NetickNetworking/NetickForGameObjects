using System;

namespace Netick.Unity
{
    /// <summary>A reference to a spawned <see cref="NetworkObject"/>, the same on every peer. A plain
    /// value: it can be a field of a networked struct, an element or key of a collection, or an RPC
    /// argument. It names an identity, not an instance: it resolves to null while that object is not
    /// on this peer, and stays null once it is destroyed, even if its slot is reused.
    ///
    /// <para><c>default</c> refers to no object. A [Networked] property or [Rpc] parameter declared as the
    /// NetworkObject itself, or as a behaviour, is stored as one of these.</para></summary>
    public struct NetworkObjectRef : IEquatable<NetworkObjectRef>
    {
        public NetId Id;

        /// <summary>Null gives none. Throws for an object that is not spawned.</summary>
        public NetworkObjectRef(NetworkObject obj)
        {
            Id = obj == null ? default : obj.ReferenceId();
        }

        /// <summary>Refers to nothing. An object that is referred to may still be absent from this peer.</summary>
        public bool IsNone => Id.LocalIndex == 0;

        /// <summary>The object as the live session has it; null if it is not on this peer. Inside a
        /// behaviour prefer <see cref="NetworkBehaviour.GetObject"/>, which follows a replay.</summary>
        public NetworkObject GetObject(NetworkSandbox sandbox) => sandbox.TryGetObject(Id, out NetworkObject obj) ? obj : null;

        public bool TryGetObject(NetworkSandbox sandbox, out NetworkObject obj) => sandbox.TryGetObject(Id, out obj);

        public static implicit operator NetworkObjectRef(NetworkObject obj) => new NetworkObjectRef(obj);

        public bool          Equals(NetworkObjectRef other) => Id.Equals(other.Id);
        public override bool Equals(object obj)             => obj is NetworkObjectRef other && Equals(other);
        public override int  GetHashCode()                  => Id.GetHashCode();
        public static bool operator ==(NetworkObjectRef a, NetworkObjectRef b) => a.Equals(b);
        public static bool operator !=(NetworkObjectRef a, NetworkObjectRef b) => !a.Equals(b);
        public override string ToString() => IsNone ? "none" : Id.ToString();
    }

    /// <summary>A reference to one behaviour of a spawned object; see <see cref="NetworkObjectRef"/>.
    /// It resolves to null when the object is absent or that behaviour is not a
    /// <typeparamref name="T"/>.</summary>
    public struct NetworkBehaviourRef<T> : IEquatable<NetworkBehaviourRef<T>> where T : NetworkBehaviour
    {
        public NetId Id;
        public int   Behaviour;

        /// <summary>Null gives none. Throws for a behaviour whose object is not spawned.</summary>
        public NetworkBehaviourRef(T behaviour)
        {
            if (behaviour == null)
            {
                Id        = default;
                Behaviour = 0;
                return;
            }

            if (behaviour.Object is null)
                throw new InvalidOperationException($"'{behaviour.name}' is not spawned, so it cannot be referenced over the network.");
            Id        = behaviour.Object.ReferenceId();
            Behaviour = behaviour.BehaviourId;
        }

        public bool IsNone => Id.LocalIndex == 0;

        /// <summary>The object the behaviour is on.</summary>
        public NetworkObjectRef Object => new NetworkObjectRef { Id = Id };

        /// <summary>The behaviour as the live session has it; null if it is not on this peer. Inside a
        /// behaviour prefer <see cref="NetworkBehaviour.GetBehaviour{T}"/>, which follows a replay.</summary>
        public T GetBehaviour(NetworkSandbox sandbox) => TryGetBehaviour(sandbox, out T behaviour) ? behaviour : null;

        public bool TryGetBehaviour(NetworkSandbox sandbox, out T behaviour)
        {
            behaviour = sandbox.TryGetObject(Id, out NetworkObject obj) ? obj.BehaviourAt(Behaviour) as T : null;
            return !(behaviour is null);
        }

        public static implicit operator NetworkBehaviourRef<T>(T behaviour) => new NetworkBehaviourRef<T>(behaviour);

        public bool          Equals(NetworkBehaviourRef<T> other) => Id.Equals(other.Id) && Behaviour == other.Behaviour;
        public override bool Equals(object obj)                   => obj is NetworkBehaviourRef<T> other && Equals(other);
        public override int  GetHashCode()                        => Id.GetHashCode() * 31 + Behaviour;
        public static bool operator ==(NetworkBehaviourRef<T> a, NetworkBehaviourRef<T> b) => a.Equals(b);
        public static bool operator !=(NetworkBehaviourRef<T> a, NetworkBehaviourRef<T> b) => !a.Equals(b);
        public override string ToString() => IsNone ? "none" : $"{Id}#{Behaviour}";
    }

    /// <summary>What a reference property last resolved to, so reading it again is a few compares and
    /// no lookup. State stays the truth: the entry is used only while the identity in state is the one
    /// it was resolved for and that object is still in the binding it had. Public because generated
    /// code holds one per reference property.</summary>
    public struct NetworkRefCache
    {
        internal NetworkObject Object;
        internal NetId         Id;
        internal int           Serial;
    }
}
