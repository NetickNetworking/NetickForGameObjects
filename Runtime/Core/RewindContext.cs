using System;
using System.Runtime.CompilerServices;

namespace Netick.Unity
{
    /// <summary>The moment a player was looking at when it sampled a tick's input: it drew <see cref="From"/> and <see cref="To"/>,
    /// <see cref="Alpha"/> of the way between. A client draws its server's ticks, a host its own. Sent with input while
    /// <see cref="NetickConfig.EnableLagCompensation"/> is on; read with <see cref="NetworkSandbox.TryGetRewindContext"/>.</summary>
    public struct RewindContext
    {
        public Tick  From;
        public Tick  To;
        public float Alpha;
    }

    internal struct RewindInput : INetworkInput
    {
        public int From, To, Alpha;

        /// <summary><paramref name="precision"/> 0 or less sends the float as it is.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int PackAlpha(float alpha, float precision) => precision > 0f ? (int)Math.Round(alpha / precision) : BitConverter.SingleToInt32Bits(alpha);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float UnpackAlpha(int alpha, float precision) => precision > 0f ? alpha * precision : BitConverter.Int32BitsToSingle(alpha);
    }
}
