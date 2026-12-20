#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>
    /// The callbacks an <see cref="IRtcSession"/> reports to
    /// <see cref="RtcSessionDriver"/>. Call them only on the thread that
    /// uses the driver (in Unity, the main thread).
    /// </summary>
    public interface IRtcSessionEvents
    {
        /// <summary>Reports a local ICE candidate to send to the remote side.</summary>
        void OnIceCandidate(in IceCandidateInit candidate);

        /// <summary>
        /// Reports a channel that the remote side created. If it is already
        /// open, call <see cref="OnChannelOpen"/> for it too.
        /// </summary>
        void OnDataChannel(IRtcDataChannel channel);

        /// <summary>Reports that a channel opened.</summary>
        void OnChannelOpen(IRtcDataChannel channel);

        /// <summary>Reports that a channel closed.</summary>
        void OnChannelClosed(IRtcDataChannel channel);

        /// <summary>
        /// Reports a received message. The driver keeps
        /// <paramref name="data"/>: give memory that the stack does not use
        /// again.
        /// </summary>
        void OnMessage(IRtcDataChannel channel, ReadOnlyMemory<byte> data);

        /// <summary>Reports that the connection failed or closed.</summary>
        void OnFailed();
    }
}
