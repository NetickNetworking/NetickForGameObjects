using Netick;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>A transport as an asset, so a launcher or a start call picks one in the inspector. Each sandbox needs a
    /// transport of its own: <see cref="MakeTransportInstance"/> makes a new one every time.</summary>
    public abstract class NetworkTransportProvider : ScriptableObject
    {
        /// <summary>A new transport for one sandbox.</summary>
        public abstract INetworkTransport MakeTransportInstance();
    }
}
