#nullable enable
namespace SignalFish.Client.Transport
{
    /// <summary>
    /// A transport that refuses an outbound frame above a fixed size, before
    /// the wire. The clients read the cap of each transport they install, so
    /// that a codec frame stays within it. <see cref="WebSocketTransport"/>
    /// and the Unity WebGL transport implement it. The clients hold any
    /// other transport to the portable frame bound only.
    /// </summary>
    internal interface IOutboundFrameCap
    {
        /// <summary>Gets the outbound frame cap: a larger frame never reaches the wire.</summary>
        int OutboundCapBytes { get; }
    }
}
