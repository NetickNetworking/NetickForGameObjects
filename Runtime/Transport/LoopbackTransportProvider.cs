using Netick;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>The in-process transport as an asset (Create > Netick > Transport > Loopback): sandboxes in one process
    /// reach each other by port, with no sockets, for trying a session in one editor and for tests.</summary>
    [CreateAssetMenu(fileName = "Loopback Transport", menuName = "Netick/Transport/Loopback", order = 2)]
    public sealed class LoopbackTransportProvider : NetworkTransportProvider
    {
        public override INetworkTransport MakeTransportInstance() => new LoopbackTransport();
    }
}
