#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>
    /// One of the two data channels that <see cref="RtcSessionDriver"/>
    /// opens to each peer, as the other Signal Fish SDKs do.
    /// </summary>
    public enum WebRtcChannel : byte
    {
        /// <summary>Sentinel for <c>default(WebRtcChannel)</c>; not a channel.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a channel. Compare against default(WebRtcChannel) instead."
        )]
        None = 0,

        /// <summary>Ordered and reliable (label <c>reliable</c>).</summary>
        Reliable = 1,

        /// <summary>Unordered, with no retransmissions (label <c>unreliable</c>).</summary>
        Unreliable = 2,
    }
}
