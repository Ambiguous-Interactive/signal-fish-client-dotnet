#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>One data channel of an <see cref="IRtcSession"/>.</summary>
    public interface IRtcDataChannel
    {
        /// <summary>Gets the channel label.</summary>
        string Label { get; }

        /// <summary>
        /// Sends one message. Returns <see langword="false"/>, and sends
        /// nothing, when the channel is not open. Copy
        /// <paramref name="data"/> if it is kept after the call returns.
        /// </summary>
        bool Send(ReadOnlyMemory<byte> data);

        /// <summary>Closes the channel.</summary>
        void Close();
    }
}
