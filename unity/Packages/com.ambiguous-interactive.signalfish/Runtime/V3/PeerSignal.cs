#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Text;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// A typed WebRTC signal: the <c>signal</c> value of the v3 <c>Signal</c>
    /// message, <c>{"Offer": "..."}</c>, <c>{"Answer": "..."}</c>, or
    /// <c>{"IceCandidate": "..."}</c>.
    /// </summary>
    public readonly struct PeerSignal : IEquatable<PeerSignal>
    {
        private static readonly byte[] OfferKey = Encoding.ASCII.GetBytes("Offer");
        private static readonly byte[] AnswerKey = Encoding.ASCII.GetBytes("Answer");
        private static readonly byte[] IceCandidateKey = Encoding.ASCII.GetBytes("IceCandidate");

        /// <summary>Gets the signal kind.</summary>
        public PeerSignalKind Kind { get; }

        /// <summary>
        /// Gets the signal value: the SDP, or the candidate payload. Empty
        /// for <c>default(PeerSignal)</c>.
        /// </summary>
        public string Value => _value ?? string.Empty;

        private readonly string? _value;

        private PeerSignal(PeerSignalKind kind, string value)
        {
            Kind = kind;
            _value = value;
        }

        /// <inheritdoc />
        public static bool operator ==(PeerSignal left, PeerSignal right) => left.Equals(right);

        /// <inheritdoc />
        public static bool operator !=(PeerSignal left, PeerSignal right) => !left.Equals(right);

        /// <summary>Creates an SDP offer signal.</summary>
        public static PeerSignal Offer(string sdp) =>
            new PeerSignal(
                PeerSignalKind.Offer,
                sdp ?? throw new ArgumentNullException(nameof(sdp))
            );

        /// <summary>Creates an SDP answer signal.</summary>
        public static PeerSignal Answer(string sdp) =>
            new PeerSignal(
                PeerSignalKind.Answer,
                sdp ?? throw new ArgumentNullException(nameof(sdp))
            );

        /// <summary>Creates a trickled ICE candidate signal.</summary>
        public static PeerSignal IceCandidate(string candidate) =>
            new PeerSignal(
                PeerSignalKind.IceCandidate,
                candidate ?? throw new ArgumentNullException(nameof(candidate))
            );

        /// <summary>
        /// Reads a relayed <c>signal</c> JSON value. Returns
        /// <see langword="false"/> for any other shape: not an object, not
        /// exactly one member, an unknown kind, a value that is not a
        /// string, or bytes after the object.
        /// </summary>
        public static bool TryParse(ReadOnlySpan<byte> json, out PeerSignal signal)
        {
            signal = default;
            JsonScanner scanner = new JsonScanner(json);
            JsonMemberState state = scanner.BeginObject();
            if (state != JsonMemberState.Member)
            {
                return false;
            }

            state = scanner.ScanMember(out Range keyRaw, out Range valueRaw);
            if (
                state != JsonMemberState.Member
                || !scanner.TryReadString(valueRaw, out string value)
            )
            {
                return false;
            }

            PeerSignalKind kind;
            if (scanner.KeyIs(keyRaw, "Offer"))
            {
                kind = PeerSignalKind.Offer;
            }
            else if (scanner.KeyIs(keyRaw, "Answer"))
            {
                kind = PeerSignalKind.Answer;
            }
            else if (scanner.KeyIs(keyRaw, "IceCandidate"))
            {
                kind = PeerSignalKind.IceCandidate;
            }
            else
            {
                return false;
            }

            if (scanner.EndMember() != JsonMemberState.EndObject)
            {
                return false;
            }

            scanner.SkipWhitespace();
            if (!scanner.IsEof)
            {
                return false;
            }

            signal = new PeerSignal(kind, value);
            return true;
        }

        /// <summary>
        /// Writes the signal as the UTF-8 JSON <c>signal</c> value of a v3
        /// <c>Signal</c> message.
        /// </summary>
        /// <exception cref="InvalidOperationException">The signal is <c>default</c>.</exception>
        public byte[] ToJson()
        {
            byte[] key = Kind switch
            {
                PeerSignalKind.Offer => OfferKey,
                PeerSignalKind.Answer => AnswerKey,
                PeerSignalKind.IceCandidate => IceCandidateKey,
                _ => throw new InvalidOperationException("A default PeerSignal has no JSON form."),
            };
            FrameBufferWriter buffer = new FrameBufferWriter();
            JsonWriter writer = new JsonWriter(buffer);
            writer.WriteByte((byte)'{');
            writer.WriteKey(key);
            writer.WriteString(Value);
            writer.WriteByte((byte)'}');
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        /// <inheritdoc />
        public bool Equals(PeerSignal other) => Kind == other.Kind && Value == other.Value;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is PeerSignal other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Kind, Value);

        /// <summary>
        /// Returns the kind only: the value carries ICE credentials (an SDP
        /// holds the ICE password) and must not reach a log by accident.
        /// </summary>
        public override string ToString() => Kind.ToString();
    }
}
