#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>The kind of a <see cref="WebRtcDriverEvent"/>.</summary>
    public enum WebRtcDriverEventKind : byte
    {
        /// <summary>Sentinel for <c>default(WebRtcDriverEventKind)</c>; not an event kind.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not an event kind. Compare against default(WebRtcDriverEventKind) instead."
        )]
        None = 0,

        /// <summary>A local signal for the controller to relay to the peer through the server.</summary>
        Signal = 1,

        /// <summary>The data path to the peer opened.</summary>
        Connected = 2,

        /// <summary>The data path to the peer closed or failed.</summary>
        Disconnected = 3,

        /// <summary>A complete data-channel message arrived from the peer.</summary>
        Data = 4,
    }
}
