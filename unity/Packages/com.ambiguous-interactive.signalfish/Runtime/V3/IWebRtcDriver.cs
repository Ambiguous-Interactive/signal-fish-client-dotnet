#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Collections.Generic;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// The seam between <see cref="MeshController"/> and a WebRTC stack. The
    /// controller calls these methods to set up connections, then calls
    /// <see cref="TryPoll"/> to take outbound signals, connection changes,
    /// and received data. Every method must return without blocking: do the
    /// real I/O on the stack's own threads or inside <see cref="TryPoll"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The controller calls the driver from one thread, the thread that
    /// polls the client. An implementation that receives callbacks on other
    /// threads must queue them and give them out from <see cref="TryPoll"/>.
    /// </para>
    /// <para>
    /// Emit each connection edge once. A second
    /// <see cref="WebRtcDriverEventKind.Connected"/> for a connected peer
    /// surfaces as a second <see cref="MeshPeerEventKind.Connected"/>; only
    /// the <c>TransportStatus</c> report to the server is deduplicated.
    /// </para>
    /// </remarks>
    public interface IWebRtcDriver
    {
        /// <summary>
        /// Sets the STUN and TURN servers for later connections. Called when a
        /// <c>SessionPlan</c> (or the ICE pre-gather of a join) gives them.
        /// </summary>
        void SetIceServers(IReadOnlyList<IceServerInfo> servers);

        /// <summary>
        /// Starts a connection to <paramref name="peer"/>. When
        /// <paramref name="initiate"/> is <see langword="true"/>, create an
        /// offer and give it out from <see cref="TryPoll"/> as a
        /// <see cref="WebRtcDriverEventKind.Signal"/>; otherwise wait for the
        /// remote offer. Obey <paramref name="initiate"/> as given: it is the
        /// server's offerer assignment.
        /// </summary>
        /// <remarks>
        /// The server can change the offerer role inside one generation (a
        /// <c>NewPeer</c> with a changed flag). Both sides get the change at
        /// different times, so a driver told to initiate can still receive
        /// the remote offer. Tolerate that glare: hold the local offer or
        /// accept the remote one, but do not fail or stall.
        /// </remarks>
        void Connect(Guid peer, string? generation, bool initiate);

        /// <summary>Gives a remote signal (offer, answer, or ICE candidate) from <paramref name="peer"/>.</summary>
        void OnSignal(Guid peer, string? generation, PeerSignal signal);

        /// <summary>
        /// Sends application bytes to <paramref name="peer"/> on its data
        /// channel (best effort). Returns <see langword="false"/> when the
        /// channel is not open, also when its
        /// <see cref="WebRtcDriverEventKind.Disconnected"/> event is still
        /// queued: the controller then tells the caller to use the server
        /// relay. Copy <paramref name="data"/> if it is kept after the call
        /// returns.
        /// </summary>
        bool Send(Guid peer, ReadOnlyMemory<byte> data);

        /// <summary>
        /// Closes the connection to <paramref name="peer"/> (the peer left, or
        /// a new plan removed it).
        /// </summary>
        /// <remarks>
        /// Discard the output that is queued for this connection and not yet
        /// polled: signals of the abandoned handshake, late connection edges,
        /// and buffered data. A later <see cref="Connect"/> for the same peer
        /// starts a new handshake.
        /// </remarks>
        void Disconnect(Guid peer);

        /// <summary>
        /// Takes the next driver output. Returns <see langword="false"/> when
        /// there is none.
        /// </summary>
        /// <remarks>
        /// The controller does not always drain to the end: it stops at the
        /// first event it surfaces and at a signal the client refused for
        /// now, so other driver calls can arrive between two polls. Every
        /// call must make progress toward <see langword="false"/>: return an
        /// event or discard it.
        /// </remarks>
        bool TryPoll(out WebRtcDriverEvent driverEvent);
    }
}
