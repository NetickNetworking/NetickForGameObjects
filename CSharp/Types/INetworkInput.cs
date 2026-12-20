namespace Netick
{
    /// <summary>Marks an unmanaged struct as an input type: a sandbox sets it each frame and behaviours
    /// fetch it. Each input type is its own stream, and every peer must use the same ones.</summary>
    public interface INetworkInput
    {
    }
}
