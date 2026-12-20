#nullable enable
namespace SignalFish.Client.V3
{
    using System.Collections.Generic;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// Creates the <see cref="IRtcSession"/> for one peer: the entry point
    /// of the port that a WebRTC stack implements for
    /// <see cref="RtcSessionDriver"/>.
    /// </summary>
    public interface IRtcSessionFactory
    {
        /// <summary>
        /// Creates a peer connection that uses <paramref name="iceServers"/>
        /// and reports to <paramref name="events"/>.
        /// </summary>
        IRtcSession Create(IReadOnlyList<IceServerInfo> iceServers, IRtcSessionEvents events);
    }
}
