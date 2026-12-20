#nullable enable
namespace SignalFish.Client.V3
{
    using SignalFish.Client.Core;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// The two signaling commands <see cref="MeshController"/> sends. Both
    /// <see cref="Polling.SignalFishPollingClient"/> and
    /// <see cref="Async.SignalFishClient"/> implement it; a test can give a
    /// fake.
    /// </summary>
    public interface IMeshSignaling
    {
        /// <summary>Relays an opaque WebRTC signal to one peer of the latest plan.</summary>
        CommandSend SendSignal(in SignalMessage message);

        /// <summary>Reports this connection's data-path transport state.</summary>
        CommandSend SendTransportStatus(in TransportStatusMessage message);
    }
}
