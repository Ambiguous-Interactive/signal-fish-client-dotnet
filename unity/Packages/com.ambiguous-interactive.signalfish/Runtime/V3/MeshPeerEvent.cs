#nullable enable
namespace SignalFish.Client.V3
{
    using System;

    /// <summary>One peer event surfaced by <see cref="MeshController.TryPoll"/>.</summary>
    public readonly struct MeshPeerEvent : IEquatable<MeshPeerEvent>
    {
        /// <summary>Gets the event kind.</summary>
        public MeshPeerEventKind Kind { get; }

        /// <summary>Gets the peer the event is about.</summary>
        public Guid Peer { get; }

        /// <summary>Gets the received bytes; meaningful only for <see cref="MeshPeerEventKind.Data"/>.</summary>
        public ReadOnlyMemory<byte> Data { get; }

        internal MeshPeerEvent(MeshPeerEventKind kind, Guid peer, ReadOnlyMemory<byte> data)
        {
            Kind = kind;
            Peer = peer;
            Data = data;
        }

        /// <inheritdoc />
        public static bool operator ==(MeshPeerEvent left, MeshPeerEvent right) =>
            left.Equals(right);

        /// <inheritdoc />
        public static bool operator !=(MeshPeerEvent left, MeshPeerEvent right) =>
            !left.Equals(right);

        /// <inheritdoc />
        public bool Equals(MeshPeerEvent other) =>
            Kind == other.Kind && Peer == other.Peer && Data.Span.SequenceEqual(other.Data.Span);

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is MeshPeerEvent other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Kind, Peer, Data.Length);

        /// <summary>Returns the kind and peer only: the data is the application's.</summary>
        public override string ToString() => Kind + "(" + Peer + ")";
    }
}
