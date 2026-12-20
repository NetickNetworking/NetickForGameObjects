using Netick;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>The UDP transport as an asset (Create > Netick > Transport > UDP).</summary>
    [CreateAssetMenu(fileName = "UDP Transport", menuName = "Netick/Transport/UDP", order = 1)]
    public sealed class UdpTransportProvider : NetworkTransportProvider
    {
        [Tooltip("Seconds without hearing from a connected peer before its connection closes. Default: 5")]
        [Range(0.5f, 60f)] public float TimeoutSeconds        = 5f;
        [Tooltip("Seconds a dial keeps trying before it fails. Default: 5")]
        [Range(0.5f, 60f)] public float ConnectTimeoutSeconds = 5f;
        [Tooltip("Connections accepted at once; further peers are refused. Default: 256")]
        [Min(1)] public int             MaxConnections        = 256;
        [Tooltip("Hand datagrams to a send thread of the transport's own, so the game's thread never waits on the OS to send. Default: on")]
        public bool                     SendThread            = true;

        public override INetworkTransport MakeTransportInstance() => new UdpTransport
        {
            TimeoutSeconds        = TimeoutSeconds,
            ConnectTimeoutSeconds = ConnectTimeoutSeconds,
            MaxConnections        = MaxConnections,
            SendThread            = SendThread,
        };
    }
}
