#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>One output of an <see cref="IWebRtcDriver"/>, taken with <see cref="IWebRtcDriver.TryPoll"/>.</summary>
    public readonly struct WebRtcDriverEvent : IEquatable<WebRtcDriverEvent>
    {
        /// <summary>Gets the event kind.</summary>
        public WebRtcDriverEventKind Kind { get; }

        /// <summary>Gets the peer the event is about.</summary>
        public Guid Peer { get; }

        /// <summary>
        /// Gets the session generation of the connection that produced the
        /// event: the value given to <see cref="IWebRtcDriver.Connect"/>.
        /// </summary>
        public string? Generation { get; }

        /// <summary>Gets the signal to relay; meaningful only for <see cref="WebRtcDriverEventKind.Signal"/>.</summary>
        public PeerSignal Signal { get; }

        /// <summary>Gets the received bytes; meaningful only for <see cref="WebRtcDriverEventKind.Data"/>.</summary>
        public ReadOnlyMemory<byte> Data { get; }

        private WebRtcDriverEvent(
            WebRtcDriverEventKind kind,
            Guid peer,
            string? generation,
            PeerSignal signal,
            ReadOnlyMemory<byte> data
        )
        {
            Kind = kind;
            Peer = peer;
            Generation = generation;
            Signal = signal;
            Data = data;
        }

        /// <inheritdoc />
        public static bool operator ==(WebRtcDriverEvent left, WebRtcDriverEvent right) =>
            left.Equals(right);

        /// <inheritdoc />
        public static bool operator !=(WebRtcDriverEvent left, WebRtcDriverEvent right) =>
            !left.Equals(right);

        /// <summary>Creates a signal for the controller to relay to <paramref name="peer"/>.</summary>
        public static WebRtcDriverEvent ForSignal(
            Guid peer,
            string? generation,
            PeerSignal signal
        ) => new WebRtcDriverEvent(WebRtcDriverEventKind.Signal, peer, generation, signal, default);

        /// <summary>Creates a connected edge for <paramref name="peer"/>.</summary>
        public static WebRtcDriverEvent ForConnected(Guid peer, string? generation) =>
            new WebRtcDriverEvent(
                WebRtcDriverEventKind.Connected,
                peer,
                generation,
                default,
                default
            );

        /// <summary>Creates a disconnected edge for <paramref name="peer"/>.</summary>
        public static WebRtcDriverEvent ForDisconnected(Guid peer, string? generation) =>
            new WebRtcDriverEvent(
                WebRtcDriverEventKind.Disconnected,
                peer,
                generation,
                default,
                default
            );

        /// <summary>
        /// Creates a received message from <paramref name="peer"/>. The
        /// controller gives <paramref name="data"/> to the application as is,
        /// so the driver must not reuse its memory.
        /// </summary>
        public static WebRtcDriverEvent ForData(
            Guid peer,
            string? generation,
            ReadOnlyMemory<byte> data
        ) => new WebRtcDriverEvent(WebRtcDriverEventKind.Data, peer, generation, default, data);

        /// <inheritdoc />
        public bool Equals(WebRtcDriverEvent other) =>
            Kind == other.Kind
            && Peer == other.Peer
            && string.Equals(Generation, other.Generation, StringComparison.Ordinal)
            && Signal == other.Signal
            && Data.Span.SequenceEqual(other.Data.Span);

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is WebRtcDriverEvent other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() =>
            HashCode.Combine(Kind, Peer, Generation, Signal, Data.Length);

        /// <summary>Returns the kind and peer only: signals carry ICE credentials and data is the application's.</summary>
        public override string ToString() => Kind + "(" + Peer + ")";
    }
}
