using UnityEngine;
using Netick;
using Netick.Unity;

namespace Netick.Samples.FPS
{
    public struct FPSInput : INetworkInput
    {
        [Networked]
        public Vector2 YawPitch { get; set; }
        [Networked]
        public Vector2 Movement { get; set; }
        public NetworkBool ShootInput;
    }
}
