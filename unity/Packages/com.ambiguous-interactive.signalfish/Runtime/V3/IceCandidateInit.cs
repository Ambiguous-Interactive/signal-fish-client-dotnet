#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Text;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// The <c>RTCIceCandidateInit</c> that an
    /// <see cref="PeerSignalKind.IceCandidate"/> signal carries as JSON
    /// text: <c>candidate</c>, <c>sdpMid</c>, <c>sdpMLineIndex</c>, and
    /// <c>usernameFragment</c>. Browsers, the Rust and Godot SDKs, and the
    /// server's reference engines use the same form.
    /// </summary>
    public readonly struct IceCandidateInit : IEquatable<IceCandidateInit>
    {
        private const uint MaxMLineIndex = ushort.MaxValue;

        private static readonly byte[] CandidateKey = Encoding.ASCII.GetBytes("candidate");
        private static readonly byte[] SdpMidKey = Encoding.ASCII.GetBytes("sdpMid");
        private static readonly byte[] SdpMLineIndexKey = Encoding.ASCII.GetBytes("sdpMLineIndex");
        private static readonly byte[] UsernameFragmentKey = Encoding.ASCII.GetBytes(
            "usernameFragment"
        );

        /// <summary>Gets the SDP <c>candidate</c> attribute; empty for the end of candidates.</summary>
        public string Candidate => _candidate ?? string.Empty;

        /// <summary>Gets the media stream id, if known.</summary>
        public string? SdpMid { get; }

        /// <summary>Gets the media line index, if known.</summary>
        public int? SdpMLineIndex { get; }

        /// <summary>Gets the ICE username fragment, if known.</summary>
        public string? UsernameFragment { get; }

        /// <summary>
        /// Gets a value indicating whether this is the end-of-candidates
        /// marker (an empty <see cref="Candidate"/>), which a driver ignores.
        /// </summary>
        public bool IsEndOfCandidates => Candidate.Length == 0;

        private readonly string? _candidate;

        /// <summary>
        /// Initializes a candidate.
        /// </summary>
        /// <param name="candidate">The SDP <c>candidate</c> attribute; empty for the end of candidates.</param>
        /// <param name="sdpMid">The media stream id, if known.</param>
        /// <param name="sdpMLineIndex">The media line index, if known (0 to 65535).</param>
        /// <param name="usernameFragment">The ICE username fragment, if known.</param>
        /// <exception cref="ArgumentNullException"><paramref name="candidate"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="sdpMLineIndex"/> is outside 0 to 65535.</exception>
        public IceCandidateInit(
            string candidate,
            string? sdpMid,
            int? sdpMLineIndex,
            string? usernameFragment
        )
        {
            if (sdpMLineIndex < 0 || sdpMLineIndex > MaxMLineIndex)
            {
                throw new ArgumentOutOfRangeException(nameof(sdpMLineIndex));
            }

            _candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
            SdpMid = sdpMid;
            SdpMLineIndex = sdpMLineIndex;
            UsernameFragment = usernameFragment;
        }

        /// <summary>
        /// Reads the JSON text of an <see cref="PeerSignalKind.IceCandidate"/>
        /// signal value. Returns <see langword="false"/> when it is not one
        /// object with a string <c>candidate</c>, when a known member has the
        /// wrong type, or when bytes follow the object. Unknown members are
        /// skipped.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
        public static bool TryParse(string json, out IceCandidateInit candidate)
        {
            if (json is null)
            {
                throw new ArgumentNullException(nameof(json));
            }

            return TryParse(Encoding.UTF8.GetBytes(json), out candidate);
        }

        /// <summary>
        /// Reads UTF-8 JSON of an <see cref="PeerSignalKind.IceCandidate"/>
        /// signal value. See <see cref="TryParse(string, out IceCandidateInit)"/>.
        /// </summary>
        public static bool TryParse(ReadOnlySpan<byte> json, out IceCandidateInit candidate)
        {
            candidate = default;
            string? text = null;
            string? sdpMid = null;
            int? sdpMLineIndex = null;
            string? usernameFragment = null;
            JsonScanner scanner = new JsonScanner(json);
            JsonMemberState state = scanner.BeginObject();
            while (state == JsonMemberState.Member)
            {
                if (
                    scanner.ScanMember(out Range keyRaw, out Range valueRaw)
                    != JsonMemberState.Member
                )
                {
                    return false;
                }

                if (scanner.KeyIs(keyRaw, "candidate"))
                {
                    if (!scanner.TryReadString(valueRaw, out string value))
                    {
                        return false;
                    }

                    text = value;
                }
                else if (scanner.KeyIs(keyRaw, "sdpMid"))
                {
                    if (!TryReadOptionalString(ref scanner, valueRaw, out sdpMid))
                    {
                        return false;
                    }
                }
                else if (scanner.KeyIs(keyRaw, "sdpMLineIndex"))
                {
                    if (scanner.TryReadNull(valueRaw))
                    {
                        sdpMLineIndex = null;
                    }
                    else if (
                        scanner.TryReadUInt32(valueRaw, out uint index)
                        && index <= MaxMLineIndex
                    )
                    {
                        sdpMLineIndex = (int)index;
                    }
                    else
                    {
                        return false;
                    }
                }
                else if (scanner.KeyIs(keyRaw, "usernameFragment"))
                {
                    if (!TryReadOptionalString(ref scanner, valueRaw, out usernameFragment))
                    {
                        return false;
                    }
                }

                state = scanner.EndMember();
            }

            if (state != JsonMemberState.EndObject || text is null)
            {
                return false;
            }

            scanner.SkipWhitespace();
            if (!scanner.IsEof)
            {
                return false;
            }

            candidate = new IceCandidateInit(text, sdpMid, sdpMLineIndex, usernameFragment);
            return true;
        }

        /// <summary>
        /// Writes the candidate as the JSON text of an
        /// <see cref="PeerSignalKind.IceCandidate"/> signal value. Members
        /// that are not known are left out.
        /// </summary>
        public string ToJson()
        {
            FrameBufferWriter buffer = new FrameBufferWriter();
            JsonWriter writer = new JsonWriter(buffer);
            bool first = true;
            writer.WriteByte((byte)'{');
            writer.WriteMemberSeparator(ref first);
            writer.WriteKey(CandidateKey);
            writer.WriteString(Candidate);
            if (SdpMid is not null)
            {
                writer.WriteMemberSeparator(ref first);
                writer.WriteKey(SdpMidKey);
                writer.WriteString(SdpMid);
            }

            if (SdpMLineIndex is int index)
            {
                writer.WriteMemberSeparator(ref first);
                writer.WriteKey(SdpMLineIndexKey);
                writer.WriteUInt32((uint)index);
            }

            if (UsernameFragment is not null)
            {
                writer.WriteMemberSeparator(ref first);
                writer.WriteKey(UsernameFragmentKey);
                writer.WriteString(UsernameFragment);
            }

            writer.WriteByte((byte)'}');
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        /// <inheritdoc />
        public bool Equals(IceCandidateInit other) =>
            Candidate == other.Candidate
            && SdpMid == other.SdpMid
            && SdpMLineIndex == other.SdpMLineIndex
            && UsernameFragment == other.UsernameFragment;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is IceCandidateInit other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() =>
            HashCode.Combine(Candidate, SdpMid, SdpMLineIndex, UsernameFragment);

        /// <summary>Compares two candidates for equality.</summary>
        public static bool operator ==(IceCandidateInit left, IceCandidateInit right) =>
            left.Equals(right);

        /// <summary>Compares two candidates for inequality.</summary>
        public static bool operator !=(IceCandidateInit left, IceCandidateInit right) =>
            !left.Equals(right);

        /// <summary>
        /// Returns the media stream id only: the candidate holds network
        /// addresses and must not reach a log by accident.
        /// </summary>
        public override string ToString() => "IceCandidateInit(" + (SdpMid ?? "?") + ")";

        private static bool TryReadOptionalString(
            ref JsonScanner scanner,
            Range valueRaw,
            out string? value
        )
        {
            if (scanner.TryReadNull(valueRaw))
            {
                value = null;
                return true;
            }

            bool read = scanner.TryReadString(valueRaw, out string text);
            value = read ? text : null;
            return read;
        }
    }
}
