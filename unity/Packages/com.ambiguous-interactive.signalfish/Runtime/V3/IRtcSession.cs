#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>
    /// One WebRTC peer connection (an <c>RTCPeerConnection</c>): the port
    /// that a WebRTC stack implements for <see cref="RtcSessionDriver"/>.
    /// Methods do not throw for an error of the stack: an operation reports
    /// it through <see cref="IRtcOperation.ErrorMessage"/>, and
    /// <see cref="AddIceCandidate"/> returns <see langword="false"/>.
    /// </summary>
    public interface IRtcSession : IDisposable
    {
        /// <summary>Starts to create an offer.</summary>
        IRtcDescriptionOperation CreateOffer();

        /// <summary>Starts to create an answer to the remote offer.</summary>
        IRtcDescriptionOperation CreateAnswer();

        /// <summary>Starts to set the local description.</summary>
        IRtcOperation SetLocalDescription(RtcDescriptionKind kind, string sdp);

        /// <summary>Starts to set the remote description.</summary>
        IRtcOperation SetRemoteDescription(RtcDescriptionKind kind, string sdp);

        /// <summary>
        /// Adds a remote ICE candidate. Returns <see langword="false"/> when
        /// the stack refuses it.
        /// </summary>
        bool AddIceCandidate(in IceCandidateInit candidate);

        /// <summary>
        /// Creates an in-band data channel (announced to the remote side).
        /// </summary>
        /// <param name="label">The channel label.</param>
        /// <param name="ordered">Whether messages arrive in order.</param>
        /// <param name="maxRetransmits">The most retransmissions, or <see langword="null"/> for a reliable channel.</param>
        IRtcDataChannel CreateDataChannel(string label, bool ordered, int? maxRetransmits);

        /// <summary>Closes the connection and its channels.</summary>
        void Close();
    }
}
