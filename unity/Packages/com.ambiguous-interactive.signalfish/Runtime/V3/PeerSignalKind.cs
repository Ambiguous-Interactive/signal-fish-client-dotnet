#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>The kind of a WebRTC signal exchanged through the server.</summary>
    public enum PeerSignalKind : byte
    {
        /// <summary>Sentinel for <c>default(PeerSignalKind)</c>; not a signal kind.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a signal kind. Compare against default(PeerSignalKind) instead."
        )]
        None = 0,

        /// <summary>An SDP offer.</summary>
        Offer = 1,

        /// <summary>An SDP answer.</summary>
        Answer = 2,

        /// <summary>
        /// A trickled ICE candidate. By convention the value is the JSON of
        /// an <c>RTCIceCandidateInit</c> (<c>candidate</c>, <c>sdpMid</c>,
        /// <c>sdpMLineIndex</c>), as browsers and the other Signal Fish SDKs
        /// send it.
        /// </summary>
        IceCandidate = 3,
    }
}
