using System;

namespace Netick.Unity
{
    /// <summary>Peers by their relation to an RPC's object: who may call it (source), and who receives it
    /// (target).</summary>
    public enum RpcPeers
    {
        StateOwner,  // the peer authoring the object's state (the server, unless state ownership moved)
        InputOwner,  // the peer providing the object's input
        Proxies,     // everyone who sees it except the state owner and the input owner
        Everyone     // as a source any peer; as a target every other peer
    }

    /// <summary>Marks the <see cref="NetworkPlayerId"/> parameter of an [Rpc] that names the one peer it is
    /// for. The RPC then reaches that peer only, whatever its target says.</summary>
    [AttributeUsage(AttributeTargets.Parameter)]
    public sealed class RpcTarget : Attribute
    {
    }

    /// <summary>The call an [Rpc] body runs for. Declare it as a parameter, <c>RpcContext ctx = default</c>:
    /// it is not sent, and the body receives it filled in.</summary>
    public readonly struct RpcContext
    {
        /// <summary>The peer that called the RPC; this peer when it runs its own call.</summary>
        public readonly NetworkPlayerId Source;

        internal RpcContext(NetworkPlayerId source) => Source = source;
    }

    /// <summary>Marks a NetworkBehaviour method as an RPC. Calling it serializes the args and
    /// sends them; the method body executes on the receiver(s) at the start of their tick. A parameter is
    /// a plain value, a string, a ReadOnlySpan of plain values, or a NetworkObject or behaviour, which
    /// is sent as a reference and arrives as the receiver's own instance (null if it has none).
    ///
    /// <para><paramref name="source"/> says who may call it and <paramref name="target"/> who receives it.
    /// A call from any other peer is not sent, and one that arrives anyway is dropped by the first peer
    /// to receive it, judged by that peer's own view of the object. An <see cref="RpcContext"/> parameter
    /// tells the body who called it.</para>
    ///
    /// <para>It is delivered in order and resent until it arrives. With <paramref name="isReliable"/> false it is
    /// sent once, which suits calls made every tick and effects that are worthless late.</para>
    ///
    /// <para>A client's call reaches the other clients through the server, which relays it after
    /// checking it. The caller runs the body itself when it is the target (the state owner calling a
    /// StateOwner RPC, say); for Everyone and Proxies it does so only with <paramref name="localInvoke"/>.</para></summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class Rpc : Attribute
    {
        public readonly RpcPeers Source;
        public readonly RpcPeers Target;
        public readonly bool     IsReliable;
        public readonly bool     LocalInvoke;

        public Rpc(RpcPeers source = RpcPeers.Everyone, RpcPeers target = RpcPeers.Everyone, bool isReliable = true, bool localInvoke = false)
        {
            Source      = source;
            Target      = target;
            IsReliable  = isReliable;
            LocalInvoke = localInvoke;
        }
    }
}
